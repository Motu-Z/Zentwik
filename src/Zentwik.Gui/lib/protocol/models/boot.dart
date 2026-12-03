import 'json_helpers.dart';

/// `BootGuardStatusDto`：启动护栏与开机调校状态。
///
/// `maximum` 是连续失败上限，界面据此显示「n/3」；`blocked` 为真表示已停手。
class BootGuardStatusDto {
  const BootGuardStatusDto({
    this.failures,
    this.maximum,
    this.blocked,
    this.lastAttemptAt,
    this.blockedAt,
    this.autoApplyTuning,
    this.smartAntiBrick,
    this.lastRunExecuted,
    this.lastRunReason,
    this.lastRunPlans = const [],
  });

  factory BootGuardStatusDto.fromJson(Map<String, Object?> json) {
    return BootGuardStatusDto(
      failures: jsonInt(json['failures']),
      maximum: jsonInt(json['maximum']),
      blocked: jsonBool(json['blocked']),
      lastAttemptAt: jsonDateTime(json['lastAttemptAt']),
      blockedAt: jsonDateTime(json['blockedAt']),
      autoApplyTuning: jsonBool(json['autoApplyTuning']),
      smartAntiBrick: jsonBool(json['smartAntiBrick']),
      lastRunExecuted: jsonBool(json['lastRunExecuted']),
      lastRunReason: jsonString(json['lastRunReason']),
      lastRunPlans: jsonStringList(json['lastRunPlans']) ?? const [],
    );
  }

  final int? failures;
  final int? maximum;
  final bool? blocked;
  final DateTime? lastAttemptAt;
  final DateTime? blockedAt;
  final bool? autoApplyTuning;
  final bool? smartAntiBrick;
  final bool? lastRunExecuted;
  final String? lastRunReason;
  final List<String> lastRunPlans;

  String get counter => '${failures ?? 0}/${maximum ?? 3}';
}

/// 导入旧版配置。`directory` 为用户目录下的 Zentwik 文件夹；`dryRun` 只统计不落盘。
class LegacyImportRequest {
  const LegacyImportRequest({this.directory, this.dryRun = false});

  final String? directory;
  final bool dryRun;

  Map<String, Object?> toJson() {
    final map = <String, Object?>{'dryRun': dryRun};
    if (directory != null && directory!.trim().isNotEmpty) {
      map['directory'] = directory!.trim();
    }
    return map;
  }
}

/// `LegacyImportResultDto`：导入统计。`skipped` 与 `warnings` 是给用户看的原因清单。
class LegacyImportResultDto {
  const LegacyImportResultDto({
    this.dryRun,
    this.directory,
    this.plans,
    this.scenes,
    this.masks,
    this.settingsUpdated,
    this.planNames = const [],
    this.sceneRules,
    this.skipped = const [],
    this.warnings = const [],
  });

  factory LegacyImportResultDto.fromJson(Map<String, Object?> json) {
    return LegacyImportResultDto(
      dryRun: jsonBool(json['dryRun']),
      directory: jsonString(json['directory']),
      plans: jsonInt(json['plans']),
      scenes: jsonInt(json['scenes']),
      masks: jsonInt(json['masks']),
      settingsUpdated: jsonBool(json['settingsUpdated']),
      planNames: jsonStringList(json['planNames']) ?? const [],
      sceneRules: jsonInt(json['sceneRules']),
      skipped: jsonStringList(json['skipped']) ?? const [],
      warnings: jsonStringList(json['warnings']) ?? const [],
    );
  }

  final bool? dryRun;
  final String? directory;
  final int? plans;
  final int? scenes;
  final int? masks;
  final bool? settingsUpdated;
  final List<String> planNames;
  final int? sceneRules;
  final List<String> skipped;
  final List<String> warnings;

  String get summary =>
      '方案 ${plans ?? 0} · 场景 ${scenes ?? 0} · 掩码 ${masks ?? 0}'
      '${settingsUpdated == true ? ' · 设置已更新' : ''}';
}
