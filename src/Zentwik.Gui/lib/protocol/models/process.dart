import 'json_helpers.dart';

/// `ProcessEntryDto`：进程表的一行。
///
/// `path` 与 `cpuPercent` 为 `null` 表示这一行不在单查范围内，不是读取失败；
/// `affinity` 与 `cpuSets` 同理，只对单查范围内的 PID 填充。
class ProcessEntryDto {
  const ProcessEntryDto({
    this.pid,
    this.name,
    this.path,
    this.priority,
    this.affinity,
    this.cpuSets,
    this.cpuPercent,
    this.rule,
    this.startTicks,
  });

  factory ProcessEntryDto.fromJson(Map<String, Object?> json) {
    return ProcessEntryDto(
      pid: jsonInt(json['pid']),
      name: jsonString(json['name']),
      path: jsonString(json['path']),
      priority: jsonString(json['priority']),
      affinity: jsonString(json['affinity']),
      cpuSets: jsonString(json['cpuSets']),
      cpuPercent: jsonDouble(json['cpuPercent']),
      rule: jsonString(json['rule']),
      startTicks: jsonInt(json['startTicks']),
    );
  }

  final int? pid;
  final String? name;
  final String? path;
  final String? priority;
  final String? affinity;
  final String? cpuSets;
  final double? cpuPercent;
  final String? rule;
  final int? startTicks;

  String get displayName => name ?? '—';
  bool get hasRule => rule != null && rule!.isNotEmpty;
}

/// 进程枚举请求。`selectedPid` 是界面上选中的行，只对它单查路径与 CPU%。
class ProcessListRequest {
  const ProcessListRequest({this.selectedPid});

  final int? selectedPid;

  Map<String, Object?> toJson() {
    final map = <String, Object?>{};
    if (selectedPid != null) map['selectedPid'] = selectedPid;
    return map;
  }
}

/// 单次下发请求。
///
/// `startTicks` 必须回传列表里的值：PID 会在进程退出后被复用，
/// 只按 PID 写等于把设置打到另一个进程上。
class ProcessApplyRequest {
  const ProcessApplyRequest({
    required this.pid,
    required this.startTicks,
    this.cpuMask,
    this.priority,
    this.cpuSets,
    this.clear = false,
  });

  final int pid;
  final int startTicks;
  final String? cpuMask;
  final String? priority;
  final String? cpuSets;
  final bool clear;

  Map<String, Object?> toJson() {
    final map = <String, Object?>{
      'pid': pid,
      'startTicks': startTicks,
      'clear': clear,
    };
    if (cpuMask != null) map['cpuMask'] = cpuMask;
    if (priority != null) map['priority'] = priority;
    if (cpuSets != null) map['cpuSets'] = cpuSets;
    return map;
  }
}

/// 单次下发结果。`success == false` 时 `error` 带原始原因（含 Win32 错误码）。
class ProcessApplyResultDto {
  const ProcessApplyResultDto({
    this.pid,
    this.cpuMask,
    this.priority,
    this.cpuSets,
    this.success,
    this.error,
  });

  factory ProcessApplyResultDto.fromJson(Map<String, Object?> json) {
    return ProcessApplyResultDto(
      pid: jsonInt(json['pid']),
      cpuMask: jsonString(json['cpuMask']),
      priority: jsonString(json['priority']),
      cpuSets: jsonString(json['cpuSets']),
      success: jsonBool(json['success']),
      error: jsonString(json['error']),
    );
  }

  final int? pid;
  final String? cpuMask;
  final String? priority;
  final String? cpuSets;
  final bool? success;
  final String? error;
}
