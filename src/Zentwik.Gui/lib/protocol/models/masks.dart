import 'json_helpers.dart';

/// `CpuMaskDto`：一条核心掩码。
///
/// `coreCount` 由服务端按位图算好，客户端不自己实现 popcount。
/// `preset == true` 的是按硬件生成的预置项，不占自建配额。
class CpuMaskDto {
  const CpuMaskDto({
    this.id,
    this.name,
    this.mask,
    this.type,
    this.coreCount,
    this.preset,
  });

  factory CpuMaskDto.fromJson(Map<String, Object?> json) {
    return CpuMaskDto(
      id: jsonString(json['id']),
      name: jsonString(json['name']),
      mask: jsonString(json['mask']),
      type: jsonString(json['type']),
      coreCount: jsonInt(json['coreCount']),
      preset: jsonBool(json['preset']),
    );
  }

  final String? id;
  final String? name;
  final String? mask;
  final String? type;
  final int? coreCount;
  final bool? preset;

  String get displayName => name ?? id ?? '—';
  bool get isPreset => preset == true;
}

/// 新建或覆盖一条掩码。`id` 为空表示新建。
class CpuMaskSaveRequest {
  const CpuMaskSaveRequest({
    this.id,
    required this.name,
    required this.mask,
    this.type,
  });

  final String? id;
  final String name;
  final String mask;
  final String? type;

  Map<String, Object?> toJson() {
    final map = <String, Object?>{
      'name': name,
      'mask': mask,
    };
    if (id != null) map['id'] = id;
    if (type != null) map['type'] = type;
    return map;
  }
}

/// 掩码库规则，与服务端 `MaskNamePolicy` / `CpuMaskRules` 保持一致。
abstract final class CpuMaskPolicy {
  /// 名称显示宽度上限：最多 6 个中文或 12 个英文。
  static const int maxNameWeight = 12;

  /// 自建掩码套数上限（预置项不占配额）。
  static const int maxCustomCount = 10;

  static const String typeCpuSets = 'cpuSets';
  static const String typeAffinityMask = 'affinityMask';

  /// 按显示宽度算名称长度：ASCII 计 1，其余（中文等）计 2。
  static int nameWeight(String name) {
    var weight = 0;
    for (final rune in name.trim().runes) {
      weight += rune <= 0x7F ? 1 : 2;
    }
    return weight;
  }

  static bool isNameValid(String name) {
    final trimmed = name.trim();
    return trimmed.isNotEmpty && nameWeight(trimmed) <= maxNameWeight;
  }
}
