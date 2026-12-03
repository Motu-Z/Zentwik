import 'package:flutter_test/flutter_test.dart';
import 'package:zentwik_gui/format/units.dart';

void main() {
  group('缺失值', () {
    test('null 一律显示占位符，不显示 0', () {
      expect(formatPercent(null), kMissingValue);
      expect(formatCelsius(null), kMissingValue);
      expect(formatWatts(null), kMissingValue);
      expect(formatCount(null), kMissingValue);
      expect(formatUptime(null), kMissingValue);
    });

    test('负值与非法值不冒充读数', () {
      expect(formatPercent(-1), kMissingValue);
      expect(formatWatts(double.nan), kMissingValue);
    });
  });

  group('格式化', () {
    test('百分比与温度保留一位小数', () {
      expect(formatPercent(12.34), '12.3%');
      expect(formatCelsius(61.25), '61.3 °C');
      expect(formatWatts(88.04), '88.0 W');
    });

    test('频率按 MHz 输入显示 GHz', () {
      expect(formatGigahertz(5450), '5.45 GHz');
      expect(formatGigahertz(null), kMissingValue);
    });

    test('字节按 1024 进位', () {
      expect(formatBytes(0), '0 B');
      expect(formatBytes(1024), '1.0 KB');
      expect(formatBytes(34359738368), '32.0 GB');
    });

    test('运行时长折叠成天/小时/分', () {
      expect(formatUptime(45), '45 秒');
      expect(formatUptime(3660), '1 小时 1 分');
      expect(formatUptime(90000), '1 天 1 小时');
    });
  });
}
