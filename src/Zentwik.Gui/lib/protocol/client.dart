import 'dart:async';
import 'dart:convert';
import 'dart:typed_data';

import '../platform/frame_channel.dart';
import 'envelope.dart';
import 'errors.dart';
import 'models/models.dart';

/// 协议操作名，与 `src/Zentwik.Contracts/Protocol.cs` 的 `Ops` 一一对应。
abstract final class Ops {
  static const String ping = 'agent.ping';
  static const String status = 'agent.status';
  static const String capabilitiesList = 'capabilities.list';

  static const String modulesList = 'modules.list';
  static const String modulesEnable = 'modules.enable';
  static const String modulesDisable = 'modules.disable';

  static const String telemetrySubscribe = 'telemetry.subscribe';
  static const String telemetryUnsubscribe = 'telemetry.unsubscribe';
  static const String telemetryHistory = 'telemetry.history';

  static const String plansList = 'plans.list';
  static const String plansGet = 'plans.get';
  static const String plansSave = 'plans.save';
  static const String plansDelete = 'plans.delete';
  static const String plansApply = 'plans.apply';
  static const String plansRevert = 'plans.revert';

  static const String scenesList = 'scenes.list';
  static const String scenesGet = 'scenes.get';
  static const String scenesSave = 'scenes.save';
  static const String scenesDelete = 'scenes.delete';
  static const String scenesActivate = 'scenes.activate';
  static const String scenesDeactivate = 'scenes.deactivate';

  static const String ledgerList = 'ledger.list';
  static const String ledgerRelease = 'ledger.release';

  static const String powerSchemesList = 'power.scheme.list';
  static const String powerSchemeCreate = 'power.scheme.create';
  static const String powerSchemeRename = 'power.scheme.rename';
  static const String powerSchemeDelete = 'power.scheme.delete';
  static const String powerSchemeBackup = 'power.scheme.backup';
  static const String powerSchemeBackups = 'power.scheme.backups';
  static const String powerSchemeRestore = 'power.scheme.restore';
  static const String powerSchemeActivate = 'power.scheme.activate';

  static const String settingsGet = 'settings.get';
  static const String settingsSet = 'settings.set';

  static const String masksList = 'masks.list';
  static const String masksSave = 'masks.save';
  static const String masksDelete = 'masks.delete';

  static const String bootGuardStatus = 'boot.guard.status';
  static const String tuningApplySaved = 'tuning.apply';
  static const String legacyImport = 'legacy.import';

  static const String processList = 'process.list';
  static const String processApply = 'process.apply';

  static const String tuningRead = 'hardware.tuning.read';
  static const String intelTuningRead = 'hardware.tuning.intel';
  static const String powerLimitRead = 'hardware.power.limit.read';
  static const String powerLimitApply = 'hardware.power.limit.apply';
  static const String curveShaperProbe = 'hardware.cs.probe';
  static const String coWrite = 'hardware.co.write';
  static const String fmaxWrite = 'hardware.fmax.write';
  static const String intelWrite = 'hardware.intel.write';
  static const String ocProbe = 'hardware.oc.probe';
  static const String ocWrite = 'hardware.oc.write';
  static const String fmaxRange = 'hardware.fmax.range';
  static const String powerLimitBaseline = 'hardware.power.limit.baseline';

  static const String diagnosticsDoctor = 'diagnostics.doctor';
  static const String diagnosticsLog = 'diagnostics.log';
  static const String diagnosticsLogExport = 'diagnostics.log.export';
}

/// 事件名，与 `Events` 一一对应。
abstract final class Events {
  static const String telemetrySample = 'telemetry.sample';
  static const String sceneChanged = 'scene.changed';
}

/// 基于 [FrameChannel] 的协议客户端。
///
/// 负责请求自增 ID 配对、并发请求分发、超时控制、事件广播流与断线清理。
class ProtocolClient {
  ProtocolClient(
    this._channel, {
    this.requestTimeout = const Duration(seconds: 15),
  });

  final FrameChannel _channel;
  final Duration requestTimeout;

  final Map<int, Completer<ResponseEnvelope>> _pending = {};
  final StreamController<TelemetryDto> _telemetryController =
      StreamController<TelemetryDto>.broadcast();
  final StreamController<Map<String, Object?>> _sceneController =
      StreamController<Map<String, Object?>>.broadcast();

  int _nextId = 1;
  bool _connected = false;
  bool _closed = false;
  Future<void>? _closeFuture;

  /// 遥测事件广播流，无人监听时不报错。
  Stream<TelemetryDto> get telemetry => _telemetryController.stream;

  /// 场景变更事件广播流，载荷为服务端原始 JSON。
  Stream<Map<String, Object?>> get sceneChanged => _sceneController.stream;

  bool get isConnected => _connected && !_closed;
  bool get isClosed => _closed;

  /// 建立连接并启动唯一的读循环。
  Future<void> connect({
    Duration timeout = const Duration(seconds: 3),
  }) async {
    if (_closed) {
      throw const ProtocolException(ErrorCodes.connectionClosed);
    }
    if (_connected) {
      return;
    }

    await _channel.connect(timeout: timeout);
    _connected = true;
    unawaited(_readLoop());
  }

  /// 发送协议请求并按 `id` 等待对应响应。
  ///
  /// 多个请求可并发在飞，不全局串行化；超时抛 [TimeoutException]，
  /// `ok == false` 或连接已关闭抛 [ProtocolException]。
  Future<ResponseEnvelope> request(
    String op, [
    Map<String, Object?>? payload,
  ]) async {
    if (_closed || !_connected) {
      throw const ProtocolException(ErrorCodes.connectionClosed);
    }

    final id = _nextId++;
    final completer = Completer<ResponseEnvelope>();
    _pending[id] = completer;

    final envelope = RequestEnvelope(id: id, op: op, payload: payload);
    final bytes = Uint8List.fromList(utf8.encode(envelope.encode()));

    try {
      await _channel.writeFrame(bytes);
    } catch (error) {
      _pending.remove(id);
      rethrow;
    }

    final response = await completer.future.timeout(
      requestTimeout,
      onTimeout: () {
        _pending.remove(id);
        throw TimeoutException('请求超时：$op', requestTimeout);
      },
    );

    if (!response.ok) {
      throw ProtocolException(
        response.error ?? ErrorCodes.internal,
        detail: response.detail,
        op: response.op,
      );
    }

    return response;
  }

  /// 幂等关闭：若仍连接则先尝试取消遥测订阅，再关闭底层通道与事件流。
  Future<void> close() {
    return _closeFuture ??= _closeInternal();
  }

  Future<void> _closeInternal() async {
    if (_connected && !_closed) {
      try {
        await request(
          Ops.telemetryUnsubscribe,
        ).timeout(const Duration(seconds: 2));
      } catch (_) {
        // 关闭阶段尽力退订，忽略退订失败或超时。
      }
    }

    _handleDisconnect();
    await _channel.close();
  }

  Future<void> _readLoop() async {
    try {
      while (!_closed) {
        final frame = await _channel.readFrame();
        if (frame == null) {
          break;
        }
        _dispatchFrame(frame);
      }
    } catch (_) {
      // 读通道异常按对端断线处理，在 finally 中统一失败挂起请求。
    } finally {
      _handleDisconnect();
    }
  }

  void _dispatchFrame(Uint8List frame) {
    final ResponseEnvelope envelope;
    try {
      envelope = ResponseEnvelope.decode(utf8.decode(frame));
    } catch (_) {
      return;
    }

    if (envelope.isEvent) {
      final data = envelope.data;
      if (envelope.op == Events.telemetrySample &&
          data is Map<String, Object?>) {
        if (!_telemetryController.isClosed) {
          _telemetryController.add(TelemetryDto.fromJson(data));
        }
      } else if (envelope.op == Events.sceneChanged &&
          data is Map<String, Object?>) {
        if (!_sceneController.isClosed) {
          _sceneController.add(data);
        }
      }
      return;
    }

    final completer = _pending.remove(envelope.id);
    if (completer != null && !completer.isCompleted) {
      completer.complete(envelope);
    }
  }

  void _handleDisconnect() {
    if (_closed) {
      return;
    }
    _closed = true;
    _connected = false;

    if (_pending.isNotEmpty) {
      final pending = List<Completer<ResponseEnvelope>>.of(_pending.values);
      _pending.clear();
      for (final completer in pending) {
        if (!completer.isCompleted) {
          completer.completeError(
            const ProtocolException(ErrorCodes.connectionClosed),
          );
        }
      }
    }

    if (!_telemetryController.isClosed) {
      unawaited(_telemetryController.close());
    }
    if (!_sceneController.isClosed) {
      unawaited(_sceneController.close());
    }
  }

  // --- 内部解析辅助 ---

  Never _malformed(String op) =>
      throw ProtocolException(ErrorCodes.protocolMalformed, op: op);

  Map<String, Object?> _asMap(ResponseEnvelope response) {
    final data = response.data;
    if (data is! Map<String, Object?>) {
      _malformed(response.op);
    }
    return data;
  }

  List<T> _asList<T>(
    ResponseEnvelope response,
    T Function(Map<String, Object?>) parse,
  ) {
    final data = response.data;
    if (data is! List) {
      return const [];
    }
    return data
        .whereType<Map<String, Object?>>()
        .map(parse)
        .toList(growable: false);
  }

  // --- 连接与状态 ---

  Future<void> ping() => request(Ops.ping);

  Future<AgentStatusDto> getStatus() async =>
      AgentStatusDto.fromJson(_asMap(await request(Ops.status)));

  Future<List<CapabilityDto>> listCapabilities() async =>
      _asList(await request(Ops.capabilitiesList), CapabilityDto.fromJson);

  // --- 模块 ---

  Future<List<ModuleDto>> listModules() async =>
      _asList(await request(Ops.modulesList), ModuleDto.fromJson);

  Future<List<ModuleDto>> enableModule(String id) async => _asList(
    await request(Ops.modulesEnable, {'id': id}),
    ModuleDto.fromJson,
  );

  Future<List<ModuleDto>> disableModule(String id) async => _asList(
    await request(Ops.modulesDisable, {'id': id}),
    ModuleDto.fromJson,
  );

  // --- 遥测 ---

  Future<SubscriptionAck> subscribeTelemetry({
    required int intervalMs,
    int? sensorIntervalMs,
  }) async {
    final payload = <String, Object?>{'intervalMs': intervalMs};
    if (sensorIntervalMs != null) {
      payload['sensorIntervalMs'] = sensorIntervalMs;
    }
    final response = await request(Ops.telemetrySubscribe, payload);
    final data = response.data;
    if (data is! Map<String, Object?>) {
      return const SubscriptionAck();
    }
    return SubscriptionAck.fromJson(data);
  }

  Future<void> unsubscribe() async {
    if (_closed || !_connected) {
      return;
    }
    await request(Ops.telemetryUnsubscribe);
  }

  Future<HistoryDto> getTelemetryHistory({int limit = 60}) async =>
      HistoryDto.fromJson(
        _asMap(await request(Ops.telemetryHistory, {'limit': limit})),
      );

  // --- 方案 ---

  Future<List<PlanSummaryDto>> listPlans() async =>
      _asList(await request(Ops.plansList), PlanSummaryDto.fromJson);

  /// 取完整方案 JSON。方案是多态类型（`planType` 判别），界面按需读取原样字段。
  Future<Map<String, Object?>> getPlan(String id) async =>
      _asMap(await request(Ops.plansGet, {'id': id}));

  /// 保存方案：`plan` 必须是含 `planType` 的完整方案对象，服务端负责递增 revision。
  Future<Map<String, Object?>> savePlan(Map<String, Object?> plan) async =>
      _asMap(await request(Ops.plansSave, plan));

  Future<void> deletePlan(String id) async =>
      request(Ops.plansDelete, {'id': id});

  Future<PlanApplyResultDto> applyPlan(PlanApplyRequest body) async =>
      PlanApplyResultDto.fromJson(
        _asMap(await request(Ops.plansApply, body.toJson())),
      );

  Future<PlanApplyResultDto> revertPlan(String id) async =>
      PlanApplyResultDto.fromJson(
        _asMap(await request(Ops.plansRevert, {'id': id})),
      );

  // --- 场景 ---

  Future<List<SceneSummaryDto>> listScenes() async =>
      _asList(await request(Ops.scenesList), SceneSummaryDto.fromJson);

  Future<Map<String, Object?>> getScene(String id) async =>
      _asMap(await request(Ops.scenesGet, {'id': id}));

  Future<Map<String, Object?>> saveScene(Map<String, Object?> scene) async =>
      _asMap(await request(Ops.scenesSave, scene));

  Future<void> deleteScene(String id) async =>
      request(Ops.scenesDelete, {'id': id});

  Future<SceneActivationDto> activateScene(String id) async =>
      SceneActivationDto.fromJson(
        _asMap(await request(Ops.scenesActivate, {'id': id})),
      );

  Future<SceneActivationDto> deactivateScene() async =>
      SceneActivationDto.fromJson(_asMap(await request(Ops.scenesDeactivate)));

  // --- 账本 ---

  Future<List<LedgerEntry>> listLedger() async =>
      _asList(await request(Ops.ledgerList), LedgerEntry.fromJson);

  /// 释放用户接管，把某个 target 交还方案或系统默认。
  Future<bool> releaseLedger(String target) async {
    final response = await request(Ops.ledgerRelease, {'id': target});
    final data = response.data;
    return data is bool ? data : false;
  }

  // --- 电源方案 ---

  Future<List<PowerSchemeDto>> listPowerSchemes() async =>
      _asList(await request(Ops.powerSchemesList), PowerSchemeDto.fromJson);

  Future<PowerSchemeDto> createPowerScheme(
    PowerSchemeCreateRequest body,
  ) async => PowerSchemeDto.fromJson(
    _asMap(await request(Ops.powerSchemeCreate, body.toJson())),
  );

  Future<PowerSchemeDto> renamePowerScheme(
    PowerSchemeNameRequest body,
  ) async => PowerSchemeDto.fromJson(
    _asMap(await request(Ops.powerSchemeRename, body.toJson())),
  );

  Future<PowerSchemeDeleteResultDto> deletePowerScheme(
    PowerSchemeDeleteRequest body,
  ) async => PowerSchemeDeleteResultDto.fromJson(
    _asMap(await request(Ops.powerSchemeDelete, body.toJson())),
  );

  Future<PowerSchemeBackupDto> backupPowerScheme(String guid) async =>
      PowerSchemeBackupDto.fromJson(
        _asMap(await request(Ops.powerSchemeBackup, {'guid': guid})),
      );

  Future<List<PowerSchemeBackupDto>> listPowerSchemeBackups() async =>
      _asList(
        await request(Ops.powerSchemeBackups),
        PowerSchemeBackupDto.fromJson,
      );

  Future<PowerSchemeRestoreResultDto> restorePowerScheme(
    PowerSchemeRestoreRequest body,
  ) async => PowerSchemeRestoreResultDto.fromJson(
    _asMap(await request(Ops.powerSchemeRestore, body.toJson())),
  );

  Future<PowerSchemeDto> activatePowerScheme(String guid) async =>
      PowerSchemeDto.fromJson(
        _asMap(await request(Ops.powerSchemeActivate, {'guid': guid})),
      );

  // --- 设置 ---

  Future<SettingsDto> getSettings() async =>
      SettingsDto.fromJson(_asMap(await request(Ops.settingsGet)));

  Future<SettingsDto> setSettings(SettingsPatch patch) async =>
      SettingsDto.fromJson(
        _asMap(await request(Ops.settingsSet, patch.toJson())),
      );

  // --- 进程 ---

  Future<List<ProcessEntryDto>> listProcesses({int? selectedPid}) async =>
      _asList(
        await request(
          Ops.processList,
          ProcessListRequest(selectedPid: selectedPid).toJson(),
        ),
        ProcessEntryDto.fromJson,
      );

  Future<ProcessApplyResultDto> applyProcess(
    ProcessApplyRequest body,
  ) async => ProcessApplyResultDto.fromJson(
    _asMap(await request(Ops.processApply, body.toJson())),
  );

  // --- 硬件调校 ---

  Future<TuningSnapshotDto> readTuning() async =>
      TuningSnapshotDto.fromJson(_asMap(await request(Ops.tuningRead)));

  Future<IntelTuningSnapshotDto> readIntelTuning() async =>
      IntelTuningSnapshotDto.fromJson(
        _asMap(await request(Ops.intelTuningRead)),
      );

  Future<PowerLimitStateDto> readPowerLimit() async =>
      PowerLimitStateDto.fromJson(_asMap(await request(Ops.powerLimitRead)));

  Future<PowerLimitApplyDto> applyPowerLimit(
    PowerLimitApplyRequest body,
  ) async => PowerLimitApplyDto.fromJson(
    _asMap(await request(Ops.powerLimitApply, body.toJson())),
  );

  Future<CurveShaperDto> probeCurveShaper() async =>
      CurveShaperDto.fromJson(_asMap(await request(Ops.curveShaperProbe)));

  Future<CoWriteResultDto> writeCo(CoWriteRequest body) async =>
      CoWriteResultDto.fromJson(
        _asMap(await request(Ops.coWrite, body.toJson())),
      );

  Future<FMaxWriteResultDto> writeFMax(FMaxWriteRequest body) async =>
      FMaxWriteResultDto.fromJson(
        _asMap(await request(Ops.fmaxWrite, body.toJson())),
      );

  Future<IntelWriteResultDto> writeIntel(IntelWriteRequest body) async =>
      IntelWriteResultDto.fromJson(
        _asMap(await request(Ops.intelWrite, body.toJson())),
      );

  Future<OcProbeDto> probeOc() async =>
      OcProbeDto.fromJson(_asMap(await request(Ops.ocProbe)));

  Future<OcWriteResultDto> writeOc(OcWriteRequest body) async =>
      OcWriteResultDto.fromJson(
        _asMap(await request(Ops.ocWrite, body.toJson())),
      );

  Future<FMaxRangeDto> probeFMaxRange() async =>
      FMaxRangeDto.fromJson(_asMap(await request(Ops.fmaxRange)));

  Future<PowerLimitStateDto> declarePowerLimitBaseline(
    PowerLimitBaselineRequest body,
  ) async => PowerLimitStateDto.fromJson(
    _asMap(await request(Ops.powerLimitBaseline, body.toJson())),
  );

  // --- 诊断 ---

  Future<DoctorDto> doctor() async =>
      DoctorDto.fromJson(_asMap(await request(Ops.diagnosticsDoctor)));

  Future<List<LogEntryDto>> logs({int limit = 200, String? level}) async =>
      _asList(
        await request(Ops.diagnosticsLog, {
          'limit': limit,
          if (level != null && level.isNotEmpty) 'level': level,
        }),
        LogEntryDto.fromJson,
      );

  /// 导出日志。`path` 留空时由服务端写到数据目录的 `logs/exports`。
  Future<LogExportResultDto> exportLogs({
    String? path,
    String? level,
    int limit = 2000,
  }) async => LogExportResultDto.fromJson(
    _asMap(
      await request(
        Ops.diagnosticsLogExport,
        LogExportRequest(path: path, level: level, limit: limit).toJson(),
      ),
    ),
  );

  // --- 掩码库 ---

  Future<List<CpuMaskDto>> listMasks() async =>
      _asList(await request(Ops.masksList), CpuMaskDto.fromJson);

  /// 新建或覆盖掩码；服务端返回覆盖后的完整列表，界面直接整表替换。
  Future<List<CpuMaskDto>> saveMask(CpuMaskSaveRequest body) async => _asList(
    await request(Ops.masksSave, body.toJson()),
    CpuMaskDto.fromJson,
  );

  Future<List<CpuMaskDto>> deleteMask(String id) async => _asList(
    await request(Ops.masksDelete, {'id': id}),
    CpuMaskDto.fromJson,
  );

  // --- 启动护栏与开机调校 ---

  Future<BootGuardStatusDto> bootGuard() async =>
      BootGuardStatusDto.fromJson(_asMap(await request(Ops.bootGuardStatus)));

  /// 用户显式点「应用」：绕过自动应用开关，成功后护栏计数清零。
  Future<BootGuardStatusDto> applySavedTuning() async =>
      BootGuardStatusDto.fromJson(_asMap(await request(Ops.tuningApplySaved)));

  // --- 旧版导入 ---

  Future<LegacyImportResultDto> importLegacy(
    LegacyImportRequest body,
  ) async => LegacyImportResultDto.fromJson(
    _asMap(await request(Ops.legacyImport, body.toJson())),
  );
}
