import 'json_helpers.dart';

/// `PlanSummaryDto`：方案列表的一行。
class PlanSummaryDto {
  const PlanSummaryDto({
    this.id,
    this.kind,
    this.name,
    this.revision,
    this.state,
    this.appliedAt,
    this.persistsAcrossReboot,
    this.outcome,
  });

  factory PlanSummaryDto.fromJson(Map<String, Object?> json) {
    return PlanSummaryDto(
      id: jsonString(json['id']),
      kind: jsonString(json['kind']),
      name: jsonString(json['name']),
      revision: jsonInt(json['revision']),
      state: jsonString(json['state']),
      appliedAt: jsonDateTime(json['appliedAt']),
      persistsAcrossReboot: jsonBool(json['persistsAcrossReboot']),
      outcome: jsonString(json['outcome']),
    );
  }

  final String? id;
  final String? kind;
  final String? name;
  final int? revision;
  final String? state;
  final DateTime? appliedAt;
  final bool? persistsAcrossReboot;
  final String? outcome;

  String get displayName => name ?? id ?? '—';
}

/// `TargetOutcomeDto`：一次应用里单个目标的期望值与实测值。
class TargetOutcomeDto {
  const TargetOutcomeDto({
    this.target,
    this.previous,
    this.desired,
    this.actual,
    this.status,
    this.failure,
  });

  factory TargetOutcomeDto.fromJson(Map<String, Object?> json) {
    return TargetOutcomeDto(
      target: jsonString(json['target']),
      previous: jsonString(json['previous']),
      desired: jsonString(json['desired']),
      actual: jsonString(json['actual']),
      status: jsonString(json['status']),
      failure: jsonString(json['failure']),
    );
  }

  final String? target;
  final String? previous;
  final String? desired;
  final String? actual;
  final String? status;
  final String? failure;

  bool get matched => status == 'verified' || status == 'applied';
}

/// `PlanApplyResultDto`：应用结果，逐目标列出回读差异。
class PlanApplyResultDto {
  const PlanApplyResultDto({
    this.planId,
    this.state,
    this.appliedAt,
    this.persistsAcrossReboot,
    this.outcome,
    this.targets = const [],
  });

  factory PlanApplyResultDto.fromJson(Map<String, Object?> json) {
    final raw = json['targets'];
    final targets = raw is List
        ? raw
            .whereType<Map<String, Object?>>()
            .map(TargetOutcomeDto.fromJson)
            .toList(growable: false)
        : const <TargetOutcomeDto>[];
    return PlanApplyResultDto(
      planId: jsonString(json['planId']),
      state: jsonString(json['state']),
      appliedAt: jsonDateTime(json['appliedAt']),
      persistsAcrossReboot: jsonBool(json['persistsAcrossReboot']),
      outcome: jsonString(json['outcome']),
      targets: targets,
    );
  }

  final String? planId;
  final String? state;
  final DateTime? appliedAt;
  final bool? persistsAcrossReboot;
  final String? outcome;
  final List<TargetOutcomeDto> targets;
}

/// `plans.apply` 载荷。`allowRaise` 只对含 TDC/EDC 的 CPU 调校方案有意义。
class PlanApplyRequest {
  const PlanApplyRequest({required this.id, this.allowRaise = false});

  final String id;
  final bool allowRaise;

  Map<String, Object?> toJson() => {
    'id': id,
    'allowRaise': allowRaise,
  };
}
