import 'package:flutter_test/flutter_test.dart';
import 'package:zentwik_gui/protocol/models/masks.dart';

void main() {
  group('掩码名称宽度', () {
    test('ASCII 计 1、中文计 2，上限 12', () {
      expect(CpuMaskPolicy.nameWeight('abcdefghijkl'), 12);
      expect(CpuMaskPolicy.nameWeight('大核大核大核'), 12);
      expect(CpuMaskPolicy.nameWeight('大核abcd'), 8);
    });

    test('空名与超宽都判非法', () {
      expect(CpuMaskPolicy.isNameValid(''), isFalse);
      expect(CpuMaskPolicy.isNameValid('   '), isFalse);
      expect(CpuMaskPolicy.isNameValid('大核大核大核大'), isFalse);
      expect(CpuMaskPolicy.isNameValid('大核大核大核'), isTrue);
      expect(CpuMaskPolicy.isNameValid('abcdefghijkl'), isTrue);
    });

    test('首尾空格不额外计权', () {
      expect(CpuMaskPolicy.nameWeight('  大核  '), 4);
    });
  });

  group('掩码库常量', () {
    test('自建上限 10 套，与 CpuMaskRules.MaxCount 一致', () {
      expect(CpuMaskPolicy.maxCustomCount, 10);
    });

    test('类型取值与 CpuMaskTypes 一致', () {
      expect(CpuMaskPolicy.typeCpuSets, 'cpuSets');
      expect(CpuMaskPolicy.typeAffinityMask, 'affinityMask');
    });
  });
}
