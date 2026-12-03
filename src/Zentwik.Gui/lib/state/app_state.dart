import 'dart:async';
import 'dart:collection';

import 'package:flutter/foundation.dart';

import '../platform/frame_channel.dart';
import '../platform/win32_pipe_channel.dart';
import '../protocol/client.dart';
import '../protocol/errors.dart';
import '../protocol/models/models.dart';

enum ConnectionPhase { idle, connecting, connected, failed }

/// 应用级状态：连接、代理概要、设置与遥测缓冲。
///
/// 页面各自持有自己的列表数据，只有跨页面共享的部分放这里，
/// 避免变成一个什么都知道的上帝对象。
class AppState extends ChangeNotifier {
  AppState({FrameChannel? channel})
    : _channel = channel ?? Win32PipeChannel();

  final FrameChannel _channel;

  ProtocolClient? _client;
  StreamSubscription<TelemetryDto>? _telemetrySub;
  StreamSubscription<Map<String, Object?>>? _sceneSub;

  ConnectionPhase _phase = ConnectionPhase.idle;
  String? _error;
  AgentStatusDto? _status;
  SettingsDto? _settings;
  List<CapabilityDto> _capabilities = const [];
  List<ModuleDto> _modules = const [];
  String? _activeSceneId;

  final Queue<TelemetryDto> _history = Queue<TelemetryDto>();
  TelemetryDto? _latest;
  int _historyCapacity = 120;

  ConnectionPhase get phase => _phase;
  String? get error => _error;
  bool get isConnected => _phase == ConnectionPhase.connected;
  AgentStatusDto? get status => _status;
  SettingsDto? get settings => _settings;
  List<CapabilityDto> get capabilities => _capabilities;
  List<ModuleDto> get modules => _modules;
  String? get activeSceneId => _activeSceneId;
  TelemetryDto? get latest => _latest;
  List<TelemetryDto> get history => _history.toList(growable: false);
  int get historyCapacity => _historyCapacity;

  /// 已连接时返回客户端；未连接返回 `null`，页面据此禁用操作而不是抛异常。
  ProtocolClient? get client => isConnected ? _client : null;

  /// 建立连接并订阅遥测。失败时保留原因，界面显示重试入口。
  Future<void> connect() async {
    if (_phase == ConnectionPhase.connecting || isConnected) {
      return;
    }

    _phase = ConnectionPhase.connecting;
    _error = null;
    notifyListeners();

    try {
      final client = ProtocolClient(_channel);
      _client = client;
      await client.connect();

      _status = await client.getStatus();
      _capabilities = await client.listCapabilities();
      _modules = await client.listModules();
      _settings = await client.getSettings();
      _activeSceneId = _status?.activeSceneId;

      _telemetrySub = client.telemetry.listen(_onTelemetry);
      _sceneSub = client.sceneChanged.listen(_onSceneChanged);

      await _prefillHistory(client);
      await _subscribe(client);

      _phase = ConnectionPhase.connected;
      notifyListeners();
    } catch (error) {
      _phase = ConnectionPhase.failed;
      _error = _describe(error);
      await _teardown();
      notifyListeners();
    }
  }

  Future<void> _prefillHistory(ProtocolClient client) async {
    try {
      final snapshot = await client.getTelemetryHistory(limit: 120);
      _historyCapacity = snapshot.capacity ?? 120;
      _history.clear();
      for (final sample in snapshot.samples) {
        _history.addLast(sample);
      }
      _latest = _history.isEmpty ? null : _history.last;
    } catch (_) {
      // 历史只是补白：拿不到就从当前帧开始积累，不影响实时刷新。
    }
  }

  Future<void> _subscribe(ProtocolClient client) async {
    final interval = _settings?.monitorIntervalMs ?? 1000;
    final sensorInterval = _settings?.sensorIntervalMs;
    final ack = await client.subscribeTelemetry(
      intervalMs: interval,
      sensorIntervalMs: sensorInterval,
    );
    // 服务端可能把间隔抬到下限，历史容量按实际节奏留够两分钟。
    final effective = ack.intervalMs ?? interval;
    if (effective > 0) {
      _historyCapacity = (120000 ~/ effective).clamp(60, 600);
    }
  }

  void _onTelemetry(TelemetryDto sample) {
    _latest = sample;
    _history.addLast(sample);
    while (_history.length > _historyCapacity) {
      _history.removeFirst();
    }
    notifyListeners();
  }

  void _onSceneChanged(Map<String, Object?> payload) {
    final id = payload['activeSceneId'] ?? payload['sceneId'];
    if (id is String) {
      _activeSceneId = id;
    } else if (payload['active'] == false) {
      _activeSceneId = null;
    }
    notifyListeners();
  }

  /// 重新拉取概要、能力与模块（改设置或改模块后调用）。
  Future<void> refreshOverview() async {
    final client = this.client;
    if (client == null) {
      return;
    }
    _status = await client.getStatus();
    _capabilities = await client.listCapabilities();
    _modules = await client.listModules();
    notifyListeners();
  }

  /// 保存设置并就地更新缓存。
  Future<void> updateSettings(SettingsPatch patch) async {
    final client = this.client;
    if (client == null) {
      throw const ProtocolException(ErrorCodes.connectionClosed);
    }
    _settings = await client.setSettings(patch);
    notifyListeners();

    // 间隔变了要重新订阅，否则界面按新节奏画、服务端仍按旧节奏推。
    if (patch.monitorIntervalMs != null || patch.sensorIntervalMs != null) {
      await _subscribe(client);
    }
  }

  /// 断开并清空会话状态；用于切换代理或退出。
  Future<void> disconnect() async {
    await _teardown();
    _phase = ConnectionPhase.idle;
    _status = null;
    _latest = null;
    _history.clear();
    notifyListeners();
  }

  Future<void> _teardown() async {
    await _telemetrySub?.cancel();
    await _sceneSub?.cancel();
    _telemetrySub = null;
    _sceneSub = null;
    final client = _client;
    _client = null;
    await client?.close();
  }

  String _describe(Object error) {
    if (error is ProtocolException) {
      return '${error.userMessage}（${error.code}）';
    }
    if (error is TimeoutException) {
      return '连接超时：代理未在预期时间内响应。';
    }
    return error.toString();
  }

  @override
  void dispose() {
    unawaited(_teardown());
    super.dispose();
  }
}
