import 'dart:convert';
import 'dart:typed_data';

import 'package:flutter_test/flutter_test.dart';
import 'package:zentwik_gui/platform/frame_channel.dart';
import 'package:zentwik_gui/protocol/client.dart';
import 'package:zentwik_gui/protocol/errors.dart';
import 'package:zentwik_gui/protocol/models/models.dart';

Uint8List _frame(Map<String, Object?> json) =>
    Uint8List.fromList(utf8.encode(jsonEncode(json)));

Map<String, Object?> _ok(int id, String op, Object? data) => {
  'v': 2,
  'id': id,
  'op': op,
  'ok': true,
  'data': data,
};

Map<String, Object?> _err(int id, String op, String code, String detail) => {
  'v': 2,
  'id': id,
  'op': op,
  'ok': false,
  'error': code,
  'detail': detail,
};

void main() {
  group('ProtocolClient 请求与解析', () {
    test('agent.status 走对了 op 并解析成 DTO', () async {
      final channel = InMemoryFrameChannel(
        replies: [
          _frame(
            _ok(1, 'agent.status', {
              'version': '0.1.0-alpha',
              'protocolVersion': 2,
              'machineName': 'TEST-PC',
              'elevated': true,
              'runningAsService': false,
              'simulated': true,
              'processorCount': 16,
              'physicalCoreCount': 8,
              'processorGroups': 1,
              'startedAt': '2026-12-03T10:00:00+08:00',
              'uptimeSeconds': 3600,
              'dataDirectory': r'C:\ProgramData\Zentwik',
              'activeSceneId': null,
              'planCount': 2,
              'sceneCount': 1,
              'ledgerEntryCount': 3,
            }),
          ),
        ],
      );

      final client = ProtocolClient(channel);
      await client.connect();
      final status = await client.getStatus();

      expect(status.version, '0.1.0-alpha');
      expect(status.physicalCoreCount, 8);
      expect(status.runningAsService, false);
      expect(status.simulated, true);

      final sent = jsonDecode(utf8.decode(channel.sent.single))
          as Map<String, Object?>;
      expect(sent['op'], 'agent.status');
      expect(sent['v'], 2);
      await client.close();
    });

    test('plans.apply 载荷带 allowRaise，结果按目标回读', () async {
      final channel = InMemoryFrameChannel(
        replies: [
          _frame(
            _ok(1, 'plans.apply', {
              'planId': 'plan-1',
              'state': 'partial',
              'appliedAt': '2026-12-03T10:00:00+08:00',
              'persistsAcrossReboot': true,
              'outcome': '1 项回读不符',
              'targets': [
                {
                  'target': 'cpu.co.0',
                  'previous': '0',
                  'desired': '-20',
                  'actual': '-20',
                  'status': 'verified',
                  'failure': null,
                },
                {
                  'target': 'cpu.fmax',
                  'previous': '5450',
                  'desired': '5650',
                  'actual': '5450',
                  'status': 'mismatch',
                  'failure': '固件钳回',
                },
              ],
            }),
          ),
        ],
      );

      final client = ProtocolClient(channel);
      await client.connect();
      final result = await client.applyPlan(
        const PlanApplyRequest(id: 'plan-1', allowRaise: true),
      );

      expect(result.state, 'partial');
      expect(result.targets, hasLength(2));
      expect(result.targets.first.matched, isTrue);
      expect(result.targets.last.failure, '固件钳回');

      final sent = jsonDecode(utf8.decode(channel.sent.single))
          as Map<String, Object?>;
      expect(sent['op'], 'plans.apply');
      expect((sent['payload'] as Map)['allowRaise'], true);
      await client.close();
    });

    test('ledger.release 返回布尔', () async {
      final channel = InMemoryFrameChannel(
        replies: [_frame(_ok(1, 'ledger.release', true))],
      );
      final client = ProtocolClient(channel);
      await client.connect();
      expect(await client.releaseLedger('cpu.co.0'), isTrue);
      await client.close();
    });

    test('ok=false 抛 ProtocolException 并带错误码', () async {
      final channel = InMemoryFrameChannel(
        replies: [
          _frame(_err(1, 'hardware.co.write', 'hardware.unavailable', 'PawnIO 未加载')),
        ],
      );
      final client = ProtocolClient(channel);
      await client.connect();

      await expectLater(
        client.writeCo(const CoWriteRequest(cores: [])),
        throwsA(
          isA<ProtocolException>()
              .having((e) => e.code, 'code', 'hardware.unavailable')
              .having((e) => e.detail, 'detail', 'PawnIO 未加载'),
        ),
      );
      await client.close();
    });
  });

  group('事件流', () {
    test('telemetry.sample 以 id=0 推入广播流', () async {
      final channel = InMemoryFrameChannel(
        replies: [
          _frame({
            'v': 2,
            'id': 0,
            'op': 'telemetry.sample',
            'ok': true,
            'data': {
              'timestamp': '2026-12-03T10:00:00+08:00',
              'cpuTotalPercent': 12.5,
              'memoryTotalBytes': 34359738368,
              'memoryAvailableBytes': 17179869184,
              'processCount': 220,
              'processorCount': 16,
              'processorUtilization': [1.0, 2.0],
            },
          }),
        ],
      );

      final client = ProtocolClient(channel);
      await client.connect();
      final sample = await client.telemetry.first.timeout(
        const Duration(seconds: 2),
      );

      expect(sample.cpuTotalPercent, 12.5);
      expect(sample.processorUtilization, [1.0, 2.0]);
      await client.close();
    });

    test('scene.changed 以 id=0 推入广播流', () async {
      final channel = InMemoryFrameChannel(
        replies: [
          _frame({
            'v': 2,
            'id': 0,
            'op': 'scene.changed',
            'ok': true,
            'data': {'activeSceneId': 'scene-game'},
          }),
        ],
      );

      final client = ProtocolClient(channel);
      await client.connect();
      final payload = await client.sceneChanged.first.timeout(
        const Duration(seconds: 2),
      );

      expect(payload['activeSceneId'], 'scene-game');
      await client.close();
    });
  });

  group('操作名与契约一致', () {
    test('关键 op 字符串不被拼错', () {
      expect(Ops.plansApply, 'plans.apply');
      expect(Ops.scenesDeactivate, 'scenes.deactivate');
      expect(Ops.powerSchemeRestore, 'power.scheme.restore');
      expect(Ops.processApply, 'process.apply');
      expect(Ops.coWrite, 'hardware.co.write');
      expect(Ops.fmaxRange, 'hardware.fmax.range');
      expect(Ops.curveShaperProbe, 'hardware.cs.probe');
      expect(Ops.powerLimitBaseline, 'hardware.power.limit.baseline');
      expect(Ops.diagnosticsDoctor, 'diagnostics.doctor');
      expect(Events.sceneChanged, 'scene.changed');
    });

    test('DS2 新增的 7 个 op 与契约一致', () {
      expect(Ops.masksList, 'masks.list');
      expect(Ops.masksSave, 'masks.save');
      expect(Ops.masksDelete, 'masks.delete');
      expect(Ops.bootGuardStatus, 'boot.guard.status');
      expect(Ops.tuningApplySaved, 'tuning.apply');
      expect(Ops.legacyImport, 'legacy.import');
      expect(Ops.diagnosticsLogExport, 'diagnostics.log.export');
    });
  });

  group('设置 16 字段', () {
    const full = {
      'language': 'zh',
      'theme': 'dark',
      'accent': 'teal',
      'uiScale': 1.25,
      'monitorIntervalMs': 500,
      'sensorIntervalMs': 2000,
      'autoApplyTuning': true,
      'smartAntiBrick': true,
      'smartHibernateAware': false,
      'watchProcesses': true,
      'startup': 'WorkerWithTray',
      'closeBehavior': 'Tray',
      'toastDurationSeconds': 5,
      'errorBubble': true,
      'notifyOnTraySuccess': false,
      'showHintText': true,
    };

    test('解析全部 16 项', () {
      final settings = SettingsDto.fromJson(full);
      expect(settings.uiScale, 1.25);
      expect(settings.autoApplyTuning, true);
      expect(settings.smartAntiBrick, true);
      expect(settings.smartHibernateAware, false);
      expect(settings.watchProcesses, true);
      expect(settings.startup, 'WorkerWithTray');
      expect(settings.closeBehavior, 'Tray');
      expect(settings.toastDurationSeconds, 5);
      expect(settings.errorBubble, true);
      expect(settings.notifyOnTraySuccess, false);
      expect(settings.showHintText, true);
    });

    test('部分更新只序列化非 null 字段', () {
      const patch = SettingsPatch(autoApplyTuning: false, startup: 'None');
      final json = patch.toJson();
      expect(json.keys.toSet(), {'autoApplyTuning', 'startup'});
      expect(json['autoApplyTuning'], false);
    });
  });

  group('掩码与导入载荷', () {
    test('masks.save 只在有 id 时带上 id', () {
      final created = const CpuMaskSaveRequest(
        name: '大核',
        mask: '0xFF',
      ).toJson();
      expect(created.containsKey('id'), isFalse);
      expect(created['name'], '大核');

      final updated = const CpuMaskSaveRequest(
        id: 'abc',
        name: '大核',
        mask: '0xFF',
        type: 'cpuSets',
      ).toJson();
      expect(updated['id'], 'abc');
      expect(updated['type'], 'cpuSets');
    });

    test('legacy.import 不带目录时只发 dryRun', () {
      expect(const LegacyImportRequest(dryRun: true).toJson(), {
        'dryRun': true,
      });
    });

    test('日志导出按 level 与 limit 组包', () {
      expect(
        const LogExportRequest(level: 'error', limit: 500).toJson(),
        {'limit': 500, 'level': 'error'},
      );
    });

    test('护栏计数按 n/max 展示', () {
      final guard = BootGuardStatusDto.fromJson({
        'failures': 2,
        'maximum': 3,
        'blocked': false,
      });
      expect(guard.counter, '2/3');
    });
  });
}
