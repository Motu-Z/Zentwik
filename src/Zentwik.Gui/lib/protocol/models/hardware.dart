import 'json_helpers.dart';

/// `CoreOffsetDto`：一个物理核的 CO 偏移。`ccd == null` 表示当前平台没有拓扑映射。
class CoreOffsetDto {
  const CoreOffsetDto({this.core, this.offset, this.ccd});

  factory CoreOffsetDto.fromJson(Map<String, Object?> json) {
    return CoreOffsetDto(
      core: jsonInt(json['core']),
      offset: jsonInt(json['offset']),
      ccd: jsonInt(json['ccd']),
    );
  }

  final int? core;
  final int? offset;
  final int? ccd;

  Map<String, Object?> toJson() => {
    'core': core,
    'offset': offset,
    'ccd': ccd,
  };

  CoreOffsetDto copyWith({int? offset}) =>
      CoreOffsetDto(core: core, offset: offset ?? this.offset, ccd: ccd);
}

/// `TuningSnapshotDto`：CPU 调校通道状态与逐核 CO。
class TuningSnapshotDto {
  const TuningSnapshotDto({
    this.availability,
    this.detail,
    this.vendor,
    this.platform,
    this.persistsAcrossReboot,
    this.simulated,
    this.cores = const [],
    this.fmaxMhz,
  });

  factory TuningSnapshotDto.fromJson(Map<String, Object?> json) {
    final raw = json['cores'];
    final cores = raw is List
        ? raw
            .whereType<Map<String, Object?>>()
            .map(CoreOffsetDto.fromJson)
            .toList(growable: false)
        : const <CoreOffsetDto>[];
    return TuningSnapshotDto(
      availability: jsonString(json['availability']),
      detail: jsonString(json['detail']),
      vendor: jsonString(json['vendor']),
      platform: jsonString(json['platform']),
      persistsAcrossReboot: jsonBool(json['persistsAcrossReboot']),
      simulated: jsonBool(json['simulated']),
      cores: cores,
      fmaxMhz: jsonInt(json['fmaxMhz']),
    );
  }

  final String? availability;
  final String? detail;
  final String? vendor;
  final String? platform;
  final bool? persistsAcrossReboot;
  final bool? simulated;
  final List<CoreOffsetDto> cores;
  final int? fmaxMhz;

  bool get available => availability == 'available';
}

/// `IntelTuningSnapshotDto`：Intel 三平面电压与 8 档睿频。
class IntelTuningSnapshotDto {
  const IntelTuningSnapshotDto({
    this.availability,
    this.detail,
    this.vendor,
    this.platform,
    this.persistsAcrossReboot,
    this.simulated,
    this.voltageOffsetMillivolts,
    this.turboRatio1Core,
    this.turboRatio8Cores,
  });

  factory IntelTuningSnapshotDto.fromJson(Map<String, Object?> json) {
    return IntelTuningSnapshotDto(
      availability: jsonString(json['availability']),
      detail: jsonString(json['detail']),
      vendor: jsonString(json['vendor']),
      platform: jsonString(json['platform']),
      persistsAcrossReboot: jsonBool(json['persistsAcrossReboot']),
      simulated: jsonBool(json['simulated']),
      voltageOffsetMillivolts: jsonInt(json['voltageOffsetMillivolts']),
      turboRatio1Core: jsonInt(json['turboRatio1Core']),
      turboRatio8Cores: jsonInt(json['turboRatio8Cores']),
    );
  }

  final String? availability;
  final String? detail;
  final String? vendor;
  final String? platform;
  final bool? persistsAcrossReboot;
  final bool? simulated;
  final int? voltageOffsetMillivolts;
  final int? turboRatio1Core;
  final int? turboRatio8Cores;

  bool get available => availability == 'available';
}

/// `hardware.co.write` 载荷：只列要写的核，服务端自己读基线。
class CoWriteRequest {
  const CoWriteRequest({required this.cores});

  final List<CoreOffsetDto> cores;

  Map<String, Object?> toJson() => {
    'cores': cores.map((core) => core.toJson()).toList(growable: false),
  };
}

/// 直写结果：`cores` 是写后 0xD5 回读的实际值，界面据此更新而不是回显请求值。
class CoWriteResultDto {
  const CoWriteResultDto({this.success, this.error, this.cores = const []});

  factory CoWriteResultDto.fromJson(Map<String, Object?> json) {
    final raw = json['cores'];
    final cores = raw is List
        ? raw
            .whereType<Map<String, Object?>>()
            .map(CoreOffsetDto.fromJson)
            .toList(growable: false)
        : const <CoreOffsetDto>[];
    return CoWriteResultDto(
      success: jsonBool(json['success']),
      error: jsonString(json['error']),
      cores: cores,
    );
  }

  final bool? success;
  final String? error;
  final List<CoreOffsetDto> cores;
}

/// `hardware.fmax.write` 载荷。
class FMaxWriteRequest {
  const FMaxWriteRequest({required this.mhz});

  final int mhz;

  Map<String, Object?> toJson() => {'mhz': mhz};
}

/// FMax 写入结果。`actualMhz` 是 0x6E 回读值；被固件钳回时 `success == false` 但仍有值。
class FMaxWriteResultDto {
  const FMaxWriteResultDto({this.success, this.error, this.actualMhz});

  factory FMaxWriteResultDto.fromJson(Map<String, Object?> json) {
    return FMaxWriteResultDto(
      success: jsonBool(json['success']),
      error: jsonString(json['error']),
      actualMhz: jsonInt(json['actualMhz']),
    );
  }

  final bool? success;
  final String? error;
  final int? actualMhz;
}

/// `FMaxRangeDto`：固件允许的 FMax 绝对窗口。`supported == false` 时三个值无意义。
class FMaxRangeDto {
  const FMaxRangeDto({
    this.supported,
    this.floorMhz,
    this.ceilingMhz,
    this.currentMhz,
    this.detail,
  });

  factory FMaxRangeDto.fromJson(Map<String, Object?> json) {
    return FMaxRangeDto(
      supported: jsonBool(json['supported']),
      floorMhz: jsonInt(json['floorMhz']),
      ceilingMhz: jsonInt(json['ceilingMhz']),
      currentMhz: jsonInt(json['currentMhz']),
      detail: jsonString(json['detail']),
    );
  }

  final bool? supported;
  final int? floorMhz;
  final int? ceilingMhz;
  final int? currentMhz;
  final String? detail;
}

/// Intel 直写：`null` 表示该项不改。`turboRatios` 按 1..8 档顺序。
class IntelWriteRequest {
  const IntelWriteRequest({
    this.coreMillivolts,
    this.graphicsMillivolts,
    this.cacheMillivolts,
    this.turboRatios,
  });

  final int? coreMillivolts;
  final int? graphicsMillivolts;
  final int? cacheMillivolts;
  final List<int>? turboRatios;

  Map<String, Object?> toJson() {
    final map = <String, Object?>{};
    if (coreMillivolts != null) map['coreMillivolts'] = coreMillivolts;
    if (graphicsMillivolts != null) {
      map['graphicsMillivolts'] = graphicsMillivolts;
    }
    if (cacheMillivolts != null) map['cacheMillivolts'] = cacheMillivolts;
    if (turboRatios != null) map['turboRatios'] = turboRatios;
    return map;
  }
}

/// Intel 写后回读值；本机是 AMD 时整条请求会失败并给出原因。
class IntelWriteResultDto {
  const IntelWriteResultDto({
    this.success,
    this.error,
    this.coreMillivolts,
    this.graphicsMillivolts,
    this.cacheMillivolts,
    this.turboRatios = const [],
  });

  factory IntelWriteResultDto.fromJson(Map<String, Object?> json) {
    final raw = json['turboRatios'];
    return IntelWriteResultDto(
      success: jsonBool(json['success']),
      error: jsonString(json['error']),
      coreMillivolts: jsonInt(json['coreMillivolts']),
      graphicsMillivolts: jsonInt(json['graphicsMillivolts']),
      cacheMillivolts: jsonInt(json['cacheMillivolts']),
      turboRatios: raw is List
          ? raw.whereType<num>().map((v) => v.toInt()).toList(growable: false)
          : const [],
    );
  }

  final bool? success;
  final String? error;
  final int? coreMillivolts;
  final int? graphicsMillivolts;
  final int? cacheMillivolts;
  final List<int> turboRatios;
}

/// `OcProbeDto`：AMD 运行时 OC 探测结果，`rawCaps` 是 RSMU 0x6F 原始返回。
class OcProbeDto {
  const OcProbeDto({this.supported, this.rawCaps, this.detail});

  factory OcProbeDto.fromJson(Map<String, Object?> json) {
    return OcProbeDto(
      supported: jsonBool(json['supported']),
      rawCaps: jsonInt(json['rawCaps']),
      detail: jsonString(json['detail']),
    );
  }

  final bool? supported;
  final int? rawCaps;
  final String? detail;
}

/// 运行时 OC 写入请求。字段为 `null` 表示这一次不动该项；电压用毫伏。
class OcWriteRequest {
  const OcWriteRequest({
    this.ocMode,
    this.allCoreMhz,
    this.perCoreMask,
    this.perCoreMhz,
    this.cpuMillivolts,
    this.pboScalar,
  });

  final bool? ocMode;
  final int? allCoreMhz;
  final int? perCoreMask;
  final int? perCoreMhz;
  final int? cpuMillivolts;
  final int? pboScalar;

  Map<String, Object?> toJson() {
    final map = <String, Object?>{};
    if (ocMode != null) map['ocMode'] = ocMode;
    if (allCoreMhz != null) map['allCoreMhz'] = allCoreMhz;
    if (perCoreMask != null) map['perCoreMask'] = perCoreMask;
    if (perCoreMhz != null) map['perCoreMhz'] = perCoreMhz;
    if (cpuMillivolts != null) map['cpuMillivolts'] = cpuMillivolts;
    if (pboScalar != null) map['pboScalar'] = pboScalar;
    return map;
  }
}

/// OC 写入结果。除 PBO Scalar 外都没有回读，`accepted` 只说明「SMU 已接受命令」。
class OcWriteResultDto {
  const OcWriteResultDto({
    this.success,
    this.accepted = const [],
    this.failed = const [],
    this.error,
  });

  factory OcWriteResultDto.fromJson(Map<String, Object?> json) {
    return OcWriteResultDto(
      success: jsonBool(json['success']),
      accepted: jsonStringList(json['accepted']) ?? const [],
      failed: jsonStringList(json['failed']) ?? const [],
      error: jsonString(json['error']),
    );
  }

  final bool? success;
  final List<String> accepted;
  final List<String> failed;
  final String? error;
}

/// `PowerLimitStateDto`：功耗墙读数。
///
/// 当前值来自 PM 表，熔断值来自 SMU fused 命令，两者不能互相替代。
/// TDC/EDC 没有回读通道，`baselineTdcAmps`/`baselineEdcAmps` 是用户声明的基线。
class PowerLimitStateDto {
  const PowerLimitStateDto({
    this.supported,
    this.available,
    this.error,
    this.stapmWatts,
    this.fastWatts,
    this.slowWatts,
    this.fusedFastWatts,
    this.fusedSlowWatts,
    this.fusedTdcAmps,
    this.fusedDetail,
    this.simulated,
    this.baselineTdcAmps,
    this.baselineEdcAmps,
  });

  factory PowerLimitStateDto.fromJson(Map<String, Object?> json) {
    return PowerLimitStateDto(
      supported: jsonBool(json['supported']),
      available: jsonBool(json['available']),
      error: jsonString(json['error']),
      stapmWatts: jsonInt(json['stapmWatts']),
      fastWatts: jsonInt(json['fastWatts']),
      slowWatts: jsonInt(json['slowWatts']),
      fusedFastWatts: jsonInt(json['fusedFastWatts']),
      fusedSlowWatts: jsonInt(json['fusedSlowWatts']),
      fusedTdcAmps: jsonInt(json['fusedTdcAmps']),
      fusedDetail: jsonString(json['fusedDetail']),
      simulated: jsonBool(json['simulated']),
      baselineTdcAmps: jsonInt(json['baselineTdcAmps']),
      baselineEdcAmps: jsonInt(json['baselineEdcAmps']),
    );
  }

  final bool? supported;
  final bool? available;
  final String? error;
  final int? stapmWatts;
  final int? fastWatts;
  final int? slowWatts;
  final int? fusedFastWatts;
  final int? fusedSlowWatts;
  final int? fusedTdcAmps;
  final String? fusedDetail;
  final bool? simulated;
  final int? baselineTdcAmps;
  final int? baselineEdcAmps;
}

/// 功耗墙写入请求，`null` 表示该项不改；功率 W、电流 A。
class PowerLimitApplyRequest {
  const PowerLimitApplyRequest({
    this.fastWatts,
    this.slowWatts,
    this.tdcAmps,
    this.edcAmps,
    this.allowRaise = false,
  });

  final int? fastWatts;
  final int? slowWatts;
  final int? tdcAmps;
  final int? edcAmps;
  final bool allowRaise;

  Map<String, Object?> toJson() {
    final map = <String, Object?>{'allowRaise': allowRaise};
    if (fastWatts != null) map['fastWatts'] = fastWatts;
    if (slowWatts != null) map['slowWatts'] = slowWatts;
    if (tdcAmps != null) map['tdcAmps'] = tdcAmps;
    if (edcAmps != null) map['edcAmps'] = edcAmps;
    return map;
  }
}

/// 单项写入结果。
class PowerLimitWriteDto {
  const PowerLimitWriteDto({
    this.item,
    this.requested,
    this.actual,
    this.state,
    this.detail,
  });

  factory PowerLimitWriteDto.fromJson(Map<String, Object?> json) {
    return PowerLimitWriteDto(
      item: jsonString(json['item']),
      requested: jsonInt(json['requested']),
      actual: jsonInt(json['actual']),
      state: jsonString(json['state']),
      detail: jsonString(json['detail']),
    );
  }

  final String? item;
  final int? requested;
  final int? actual;
  final String? state;
  final String? detail;

  bool get verified => state == 'verified' || state == 'applied';
}

/// 功耗墙写入结果。`note` 只描述回读比例，不代替用户换算。
class PowerLimitApplyDto {
  const PowerLimitApplyDto({
    this.items = const [],
    this.beforeFastWatts,
    this.beforeSlowWatts,
    this.afterFastWatts,
    this.afterSlowWatts,
    this.rejectedReason,
    this.simulated,
    this.note,
  });

  factory PowerLimitApplyDto.fromJson(Map<String, Object?> json) {
    final raw = json['items'];
    return PowerLimitApplyDto(
      items: raw is List
          ? raw
              .whereType<Map<String, Object?>>()
              .map(PowerLimitWriteDto.fromJson)
              .toList(growable: false)
          : const [],
      beforeFastWatts: jsonInt(json['beforeFastWatts']),
      beforeSlowWatts: jsonInt(json['beforeSlowWatts']),
      afterFastWatts: jsonInt(json['afterFastWatts']),
      afterSlowWatts: jsonInt(json['afterSlowWatts']),
      rejectedReason: jsonString(json['rejectedReason']),
      simulated: jsonBool(json['simulated']),
      note: jsonString(json['note']),
    );
  }

  final List<PowerLimitWriteDto> items;
  final int? beforeFastWatts;
  final int? beforeSlowWatts;
  final int? afterFastWatts;
  final int? afterSlowWatts;
  final String? rejectedReason;
  final bool? simulated;
  final String? note;
}

/// 声明 TDC/EDC 基线。`null` 表示该项未声明；两项都为 `null` 即清空。
class PowerLimitBaselineRequest {
  const PowerLimitBaselineRequest({this.tdcAmps, this.edcAmps});

  final int? tdcAmps;
  final int? edcAmps;

  Map<String, Object?> toJson() => {
    'tdcAmps': tdcAmps,
    'edcAmps': edcAmps,
  };
}

/// `CurveShaperDto`：Curve Shaper 探测结果。`values` 为 15 项（频段 0→4 的低/中/高）。
class CurveShaperDto {
  const CurveShaperDto({this.supported, this.values, this.detail});

  factory CurveShaperDto.fromJson(Map<String, Object?> json) {
    final raw = json['values'];
    return CurveShaperDto(
      supported: jsonBool(json['supported']),
      values: raw is List
          ? raw.whereType<num>().map((v) => v.toInt()).toList(growable: false)
          : null,
      detail: jsonString(json['detail']),
    );
  }

  final bool? supported;
  final List<int>? values;
  final String? detail;

  bool get hasValues => values != null && values!.isNotEmpty;
}
