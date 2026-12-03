import 'dart:io';

import 'package:flutter_test/flutter_test.dart';
import 'package:zentwik_gui/platform/win32_pipe_channel.dart';
import 'package:zentwik_gui/protocol/client.dart';

/// 真机联调：连本机 `\\.\pipe\zentwik-agent`，验证协议与遥测。
///
/// 默认跳过，避免没有代理的机器上误报失败。跑法：
/// `ZENTWIK_LIVE=1 flutter test test/agent_pipe_live_test.dart`
void main() {
  final live = Platform.environment['ZENTWIK_LIVE'] == '1';

  group('真实 Agent 管道', () {
    test('连接、取状态、订阅遥测', () async {
      final client = ProtocolClient(Win32PipeChannel());
      await client.connect();

      final status = await client.getStatus();
      expect(status.protocolVersion, 2);
      expect(status.processorCount, greaterThan(0));

      final capabilities = await client.listCapabilities();
      expect(capabilities, isNotEmpty);

      final ack = await client.subscribeTelemetry(intervalMs: 1000);
      expect(ack.intervalMs, isNotNull);

      final sample = await client.telemetry.first.timeout(
        const Duration(seconds: 5),
      );
      expect(sample.processorCount, greaterThan(0));
      expect(sample.memoryTotalBytes, greaterThan(0));

      // DS2 新增契约：掩码库与启动护栏都要能读通。
      final masks = await client.listMasks();
      expect(masks, isNotNull);
      final guard = await client.bootGuard();
      expect(guard.maximum, greaterThan(0));

      final settings = await client.getSettings();
      expect(settings.toastDurationSeconds, isNotNull);

      await client.close();
    }, skip: live ? false : '需要本机 Agent 在线，设 ZENTWIK_LIVE=1 开启');
  });
}
