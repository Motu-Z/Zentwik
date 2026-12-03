import 'json_helpers.dart';

/// `PowerSchemeDto`：一个 Windows 电源方案。
///
/// `visible == false` 表示方案存在且可读写，但不出现在枚举里（需激活才短暂可见）。
class PowerSchemeDto {
  const PowerSchemeDto({
    this.guid,
    this.name,
    this.active,
    this.builtIn,
    this.visible,
  });

  factory PowerSchemeDto.fromJson(Map<String, Object?> json) {
    return PowerSchemeDto(
      guid: jsonString(json['guid']),
      name: jsonString(json['name']),
      active: jsonBool(json['active']),
      builtIn: jsonBool(json['builtIn']),
      visible: jsonBool(json['visible']),
    );
  }

  final String? guid;
  final String? name;
  final bool? active;
  final bool? builtIn;
  final bool? visible;

  String get displayName => name ?? guid ?? '—';
}

/// `PowerSchemeBackupDto`：一份方案备份。`id` 即备份文件名，用它恢复。
class PowerSchemeBackupDto {
  const PowerSchemeBackupDto({
    this.id,
    this.path,
    this.sourceGuid,
    this.name,
    this.visible,
    this.createdAt,
    this.settingCount,
    this.unreadableCount,
    this.portablePath,
  });

  factory PowerSchemeBackupDto.fromJson(Map<String, Object?> json) {
    return PowerSchemeBackupDto(
      id: jsonString(json['id']),
      path: jsonString(json['path']),
      sourceGuid: jsonString(json['sourceGuid']),
      name: jsonString(json['name']),
      visible: jsonBool(json['visible']),
      createdAt: jsonDateTime(json['createdAt']),
      settingCount: jsonInt(json['settingCount']),
      unreadableCount: jsonInt(json['unreadableCount']),
      portablePath: jsonString(json['portablePath']),
    );
  }

  final String? id;
  final String? path;
  final String? sourceGuid;
  final String? name;
  final bool? visible;
  final DateTime? createdAt;
  final int? settingCount;
  final int? unreadableCount;
  final String? portablePath;

  String get displayName => name ?? id ?? '—';
}

/// `PowerSchemeDeleteResultDto`：删除结果，`backup` 为删除前自动生成的备份。
class PowerSchemeDeleteResultDto {
  const PowerSchemeDeleteResultDto({
    this.guid,
    this.deleted,
    this.backup,
  });

  factory PowerSchemeDeleteResultDto.fromJson(Map<String, Object?> json) {
    final raw = json['backup'];
    return PowerSchemeDeleteResultDto(
      guid: jsonString(json['guid']),
      deleted: jsonBool(json['deleted']),
      backup: raw is Map<String, Object?>
          ? PowerSchemeBackupDto.fromJson(raw)
          : null,
    );
  }

  final String? guid;
  final bool? deleted;
  final PowerSchemeBackupDto? backup;
}

/// `PowerSchemeRestoreResultDto`：恢复结果与写入统计。
class PowerSchemeRestoreResultDto {
  const PowerSchemeRestoreResultDto({
    this.scheme,
    this.applied,
    this.failed,
    this.failures = const [],
    this.sourceVisible,
  });

  factory PowerSchemeRestoreResultDto.fromJson(Map<String, Object?> json) {
    final rawScheme = json['scheme'];
    return PowerSchemeRestoreResultDto(
      scheme: rawScheme is Map<String, Object?>
          ? PowerSchemeDto.fromJson(rawScheme)
          : null,
      applied: jsonInt(json['applied']),
      failed: jsonInt(json['failed']),
      failures: jsonStringList(json['failures']) ?? const [],
      sourceVisible: jsonBool(json['sourceVisible']),
    );
  }

  final PowerSchemeDto? scheme;
  final int? applied;
  final int? failed;
  final List<String> failures;
  final bool? sourceVisible;
}

/// 以模板派生新方案：`template` 可为内置 GUID 或现有方案 GUID。
class PowerSchemeCreateRequest {
  const PowerSchemeCreateRequest({required this.template, required this.name});

  final String template;
  final String name;

  Map<String, Object?> toJson() => {'template': template, 'name': name};
}

/// 改名：`guid` 定位方案，`name` 是新显示名。
class PowerSchemeNameRequest {
  const PowerSchemeNameRequest({required this.guid, required this.name});

  final String guid;
  final String name;

  Map<String, Object?> toJson() => {'guid': guid, 'name': name};
}

/// 按 GUID 定位一个电源方案。
class PowerSchemeTarget {
  const PowerSchemeTarget({required this.guid});

  final String guid;

  Map<String, Object?> toJson() => {'guid': guid};
}

/// 删除电源方案。`noBackup == true` 表示不留备份（默认留）。
class PowerSchemeDeleteRequest {
  const PowerSchemeDeleteRequest({required this.guid, this.noBackup = false});

  final String guid;
  final bool noBackup;

  Map<String, Object?> toJson() => {'guid': guid, 'noBackup': noBackup};
}

/// 从备份恢复：`backup` 可为备份 ID，也可为备份文件路径。
class PowerSchemeRestoreRequest {
  const PowerSchemeRestoreRequest({required this.backup});

  final String backup;

  Map<String, Object?> toJson() => {'backup': backup};
}
