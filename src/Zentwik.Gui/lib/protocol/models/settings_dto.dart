import 'json_helpers.dart';

/// `SettingsDto`：16 项用户设置，与 `Zentwik.Domain/Settings/UserSettings.cs` 一一对应。
class SettingsDto {
  const SettingsDto({
    this.language,
    this.theme,
    this.accent,
    this.uiScale,
    this.monitorIntervalMs,
    this.sensorIntervalMs,
    this.autoApplyTuning,
    this.smartAntiBrick,
    this.smartHibernateAware,
    this.watchProcesses,
    this.startup,
    this.closeBehavior,
    this.toastDurationSeconds,
    this.errorBubble,
    this.notifyOnTraySuccess,
    this.showHintText,
  });

  factory SettingsDto.fromJson(Map<String, Object?> json) {
    return SettingsDto(
      language: jsonString(json['language']),
      theme: jsonString(json['theme']),
      accent: jsonString(json['accent']),
      uiScale: jsonDouble(json['uiScale']),
      monitorIntervalMs: jsonInt(json['monitorIntervalMs']),
      sensorIntervalMs: jsonInt(json['sensorIntervalMs']),
      autoApplyTuning: jsonBool(json['autoApplyTuning']),
      smartAntiBrick: jsonBool(json['smartAntiBrick']),
      smartHibernateAware: jsonBool(json['smartHibernateAware']),
      watchProcesses: jsonBool(json['watchProcesses']),
      startup: jsonString(json['startup']),
      closeBehavior: jsonString(json['closeBehavior']),
      toastDurationSeconds: jsonInt(json['toastDurationSeconds']),
      errorBubble: jsonBool(json['errorBubble']),
      notifyOnTraySuccess: jsonBool(json['notifyOnTraySuccess']),
      showHintText: jsonBool(json['showHintText']),
    );
  }

  final String? language;
  final String? theme;
  final String? accent;
  final double? uiScale;
  final int? monitorIntervalMs;
  final int? sensorIntervalMs;
  final bool? autoApplyTuning;
  final bool? smartAntiBrick;
  final bool? smartHibernateAware;
  final bool? watchProcesses;
  final String? startup;
  final String? closeBehavior;
  final int? toastDurationSeconds;
  final bool? errorBubble;
  final bool? notifyOnTraySuccess;
  final bool? showHintText;
}

/// `settings.set` 部分更新载荷，只序列化非 `null` 字段。
class SettingsPatch {
  const SettingsPatch({
    this.language,
    this.theme,
    this.accent,
    this.uiScale,
    this.monitorIntervalMs,
    this.sensorIntervalMs,
    this.startup,
    this.closeBehavior,
    this.autoApplyTuning,
    this.smartAntiBrick,
    this.smartHibernateAware,
    this.watchProcesses,
    this.errorBubble,
    this.notifyOnTraySuccess,
    this.showHintText,
    this.toastDurationSeconds,
  });

  final String? language;
  final String? theme;
  final String? accent;
  final double? uiScale;
  final int? monitorIntervalMs;
  final int? sensorIntervalMs;
  final String? startup;
  final String? closeBehavior;
  final bool? autoApplyTuning;
  final bool? smartAntiBrick;
  final bool? smartHibernateAware;
  final bool? watchProcesses;
  final bool? errorBubble;
  final bool? notifyOnTraySuccess;
  final bool? showHintText;
  final int? toastDurationSeconds;

  Map<String, Object?> toJson() {
    final map = <String, Object?>{};
    if (language != null) map['language'] = language;
    if (theme != null) map['theme'] = theme;
    if (accent != null) map['accent'] = accent;
    if (uiScale != null) map['uiScale'] = uiScale;
    if (monitorIntervalMs != null) map['monitorIntervalMs'] = monitorIntervalMs;
    if (sensorIntervalMs != null) map['sensorIntervalMs'] = sensorIntervalMs;
    if (startup != null) map['startup'] = startup;
    if (closeBehavior != null) map['closeBehavior'] = closeBehavior;
    if (autoApplyTuning != null) map['autoApplyTuning'] = autoApplyTuning;
    if (smartAntiBrick != null) map['smartAntiBrick'] = smartAntiBrick;
    if (smartHibernateAware != null) {
      map['smartHibernateAware'] = smartHibernateAware;
    }
    if (watchProcesses != null) map['watchProcesses'] = watchProcesses;
    if (errorBubble != null) map['errorBubble'] = errorBubble;
    if (notifyOnTraySuccess != null) {
      map['notifyOnTraySuccess'] = notifyOnTraySuccess;
    }
    if (showHintText != null) map['showHintText'] = showHintText;
    if (toastDurationSeconds != null) {
      map['toastDurationSeconds'] = toastDurationSeconds;
    }
    return map;
  }
}

/// 线上取值常量，避免界面里散落魔法字符串。
abstract final class SettingsValues {
  /// 开机自启形态，对应 `UserSettingsRules.Startups`。
  static const String startupNone = 'None';
  static const String startupServiceOnly = 'WorkerOnly';
  static const String startupServiceTray = 'WorkerWithTray';
  static const String startupServiceWindow = 'WorkerWithUI';

  /// 关闭主窗口行为，对应 `UserSettingsRules.CloseBehaviors`。
  static const String closeExit = 'Exit';
  static const String closeTray = 'Tray';
  static const String closeWorkerOnly = 'WorkerOnly';
}
