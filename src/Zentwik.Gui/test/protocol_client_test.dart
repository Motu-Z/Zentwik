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
  });
}
