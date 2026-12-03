import 'dart:async';

import 'package:dynamic_color/dynamic_color.dart';
import 'package:flutter/widgets.dart';

import 'app.dart';
import 'state/app_state.dart';

void main() {
  WidgetsFlutterBinding.ensureInitialized();
  runApp(const ZentwikBootstrap());
}

/// 先取系统强调色再建界面：强调色是主题种子的来源之一，
/// 拿到之后再建 [ZentwikApp] 可以避免首帧用错色再跳一次。
class ZentwikBootstrap extends StatefulWidget {
  const ZentwikBootstrap({super.key});

  @override
  State<ZentwikBootstrap> createState() => _ZentwikBootstrapState();
}

class _ZentwikBootstrapState extends State<ZentwikBootstrap> {
  final AppState _state = AppState();
  Color? _systemAccent;
  bool _ready = false;

  @override
  void initState() {
    super.initState();
    unawaited(_boot());
  }

  Future<void> _boot() async {
    try {
      _systemAccent = await DynamicColorPlugin.getAccentColor();
    } catch (_) {
      // 取不到系统强调色就用默认蓝，不阻断启动。
    }
    if (!mounted) {
      return;
    }
    setState(() => _ready = true);
    unawaited(_state.connect());
  }

  @override
  void dispose() {
    _state.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    if (!_ready) {
      return const ColoredBox(color: Color(0xFF101114));
    }
    return ZentwikApp(state: _state, systemAccent: _systemAccent);
  }
}
