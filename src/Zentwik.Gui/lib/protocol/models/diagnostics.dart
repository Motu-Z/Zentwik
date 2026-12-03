import 'capability_dto.dart';
import 'json_helpers.dart';
import 'module_dto.dart';

/// `LogEntryDto`：一条诊断日志。
class LogEntryDto {
  const LogEntryDto({this.timestamp, this.level, this.message});

  factory LogEntryDto.fromJson(Map<String, Object?> json) {
    return LogEntryDto(
      timestamp: jsonDateTime(json['timestamp']),
      level: jsonString(json['level']),
      message: jsonString(json['message']),
    );
  }

  final DateTime? timestamp;
  final String? level;
  final String? message;

  String get displayLevel => (level ?? 'info').toUpperCase();
}

/// `DoctorDto`：运行模式、路径、模块状态与最近错误。
class DoctorDto {
  const DoctorDto({
    this.version,
    this.protocolVersion,
    this.machineName,
    this.elevated,
    this.runningAsService,
    this.simulated,
    this.startedAt,
    this.uptimeSeconds,
    this.dataDirectory,
    this.statePath,
    this.logDirectory,
    this.planCount,
    this.sceneCount,
    this.ledgerEntryCount,
    this.activeSceneId,
    this.capabilities = const [],
    this.modules = const [],
    this.recentErrors = const [],
  });

  factory DoctorDto.fromJson(Map<String, Object?> json) {
    final rawCaps = json['capabilities'];
    final rawModules = json['modules'];
    final rawErrors = json['recentErrors'];
    return DoctorDto(
      version: jsonString(json['version']),
      protocolVersion: jsonInt(json['protocolVersion']),
      machineName: jsonString(json['machineName']),
      elevated: jsonBool(json['elevated']),
      runningAsService: jsonBool(json['runningAsService']),
      simulated: jsonBool(json['simulated']),
      startedAt: jsonDateTime(json['startedAt']),
      uptimeSeconds: jsonInt(json['uptimeSeconds']),
      dataDirectory: jsonString(json['dataDirectory']),
      statePath: jsonString(json['statePath']),
      logDirectory: jsonString(json['logDirectory']),
      planCount: jsonInt(json['planCount']),
      sceneCount: jsonInt(json['sceneCount']),
      ledgerEntryCount: jsonInt(json['ledgerEntryCount']),
      activeSceneId: jsonString(json['activeSceneId']),
      capabilities: rawCaps is List
          ? rawCaps
              .whereType<Map<String, Object?>>()
              .map(CapabilityDto.fromJson)
              .toList(growable: false)
          : const [],
      modules: rawModules is List
          ? rawModules
              .whereType<Map<String, Object?>>()
              .map(ModuleDto.fromJson)
              .toList(growable: false)
          : const [],
      recentErrors: rawErrors is List
          ? rawErrors
              .whereType<Map<String, Object?>>()
              .map(LogEntryDto.fromJson)
              .toList(growable: false)
          : const [],
    );
  }

  final String? version;
  final int? protocolVersion;
  final String? machineName;
  final bool? elevated;
  final bool? runningAsService;
  final bool? simulated;
  final DateTime? startedAt;
  final int? uptimeSeconds;
  final String? dataDirectory;
  final String? statePath;
  final String? logDirectory;
  final int? planCount;
  final int? sceneCount;
  final int? ledgerEntryCount;
  final String? activeSceneId;
  final List<CapabilityDto> capabilities;
  final List<ModuleDto> modules;
  final List<LogEntryDto> recentErrors;
}
