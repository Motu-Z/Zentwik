import 'json_helpers.dart';

/// `SceneSummaryDto`：场景列表的一行。
class SceneSummaryDto {
  const SceneSummaryDto({
    this.id,
    this.name,
    this.priority,
    this.enabled,
    this.targetPlanIds = const [],
    this.lastActivatedAt,
    this.active,
    this.lastOutcome,
  });

  factory SceneSummaryDto.fromJson(Map<String, Object?> json) {
    return SceneSummaryDto(
      id: jsonString(json['id']),
      name: jsonString(json['name']),
      priority: jsonInt(json['priority']),
      enabled: jsonBool(json['enabled']),
      targetPlanIds: jsonStringList(json['targetPlanIds']) ?? const [],
      lastActivatedAt: jsonDateTime(json['lastActivatedAt']),
      active: jsonBool(json['active']),
      lastOutcome: jsonString(json['lastOutcome']),
    );
  }

  final String? id;
  final String? name;
  final int? priority;
  final bool? enabled;
  final List<String> targetPlanIds;
  final DateTime? lastActivatedAt;
  final bool? active;
  final String? lastOutcome;

  String get displayName => name ?? id ?? '—';
}

/// `SceneActivationDto`：激活/停用场景的结果。
class SceneActivationDto {
  const SceneActivationDto({
    this.sceneId,
    this.active,
    this.outcome,
    this.planIds = const [],
  });

  factory SceneActivationDto.fromJson(Map<String, Object?> json) {
    return SceneActivationDto(
      sceneId: jsonString(json['sceneId']),
      active: jsonBool(json['active']),
      outcome: jsonString(json['outcome']),
      planIds: jsonStringList(json['planIds']) ?? const [],
    );
  }

  final String? sceneId;
  final bool? active;
  final String? outcome;
  final List<String> planIds;
}
