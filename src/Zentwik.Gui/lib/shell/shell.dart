import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../pages/log_page.dart';
import '../pages/monitor_page.dart';
import '../pages/plan_page.dart';
import '../pages/power_page.dart';
import '../pages/process_page.dart';
import '../pages/scene_page.dart';
import '../pages/settings_page.dart';
import '../pages/tuning_page.dart';
import '../state/app_scope.dart';
import '../state/app_state.dart';
import '../ui/icons/app_glyphs.dart';

/// 应用外壳：左侧导航 + 内容区 + 底部连接状态条。
class ShellPage extends StatefulWidget {
  const ShellPage({super.key});

  @override
  State<ShellPage> createState() => _ShellPageState();
}

class _ShellPageState extends State<ShellPage> {
  int _index = 0;
  bool _expanded = true;

  static const _destinations = <SidebarDestination>[
    SidebarDestination(glyph: AppGlyphs.dashboard, label: '监控'),
    SidebarDestination(glyph: AppGlyphs.profiles, label: '方案'),
    SidebarDestination(glyph: AppGlyphs.sliders, label: '调校'),
    SidebarDestination(glyph: AppGlyphs.connections, label: '进程'),
    SidebarDestination(glyph: AppGlyphs.bolt, label: '电源'),
    SidebarDestination(glyph: AppGlyphs.layers, label: '场景'),
    SidebarDestination(glyph: AppGlyphs.logs, label: '日志'),
    SidebarDestination(glyph: AppGlyphs.settings, label: '设置'),
  ];

  static const _pages = <Widget>[
    MonitorPage(),
    PlanPage(),
    TuningPage(),
    ProcessPage(),
    PowerPage(),
    ScenePage(),
    LogPage(),
    SettingsPage(),
  ];

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    return Surface(
      color: SurfaceLevel.page.colorOf(colorScheme),
      child: Row(
        crossAxisAlignment: CrossAxisAlignment.stretch,
        children: [
          NavigationSidebar(
            destinations: _destinations,
            selectedIndex: _index,
            expanded: _expanded,
            onSelected: (index) => setState(() => _index = index),
            onToggle: () => setState(() => _expanded = !_expanded),
          ),
          Expanded(
            child: Column(
              children: [
                Expanded(child: _pages[_index]),
                const _ConnectionBar(),
              ],
            ),
          ),
        ],
      ),
    );
  }
}

/// 底部状态条：连接阶段、代理版本、活动场景。
///
/// 断开时给出重试入口，而不是让每个页面各自弹一次错。
class _ConnectionBar extends StatelessWidget {
  const _ConnectionBar();

  @override
  Widget build(BuildContext context) {
    final state = AppStateScope.of(context);
    final colorScheme = context.colorScheme;
    final (label, color) = switch (state.phase) {
      ConnectionPhase.connected => ('已连接', colorScheme.primary),
      ConnectionPhase.connecting => ('正在连接…', colorScheme.onSurfaceVariant),
      ConnectionPhase.failed => ('未连接', colorScheme.error),
      ConnectionPhase.idle => ('未连接', colorScheme.onSurfaceVariant),
    };

    final status = state.status;
    final detail = state.phase == ConnectionPhase.failed
        ? (state.error ?? '无法连接 zentwik-agent')
        : [
            if (status != null) '代理 ${status.version ?? '—'}',
            if (status != null) '协议 v${status.protocolVersion ?? '—'}',
            if (status?.simulated == true) '模拟数据',
            if (status?.elevated != true) '未提权',
            if (state.activeSceneId != null) '场景 ${state.activeSceneId}',
          ].join(' · ');

    return Container(
      height: 32,
      padding: const EdgeInsets.symmetric(horizontal: 16),
      decoration: BoxDecoration(
        color: SurfaceLevel.block.colorOf(colorScheme),
        border: Border(
          top: BorderSide(color: colorScheme.outline.withValues(alpha: 0.2)),
        ),
      ),
      child: Row(
        children: [
          Container(
            width: 8,
            height: 8,
            decoration: BoxDecoration(color: color, shape: BoxShape.circle),
          ),
          const SizedBox(width: 8),
          Text(
            label,
            style: AppTextStyle.caption1.of(
              context,
              emphasized: true,
            ).copyWith(color: color),
          ),
          const SizedBox(width: 12),
          Expanded(
            child: Text(
              detail,
              maxLines: 1,
              overflow: TextOverflow.ellipsis,
              style: AppTextStyle.caption1
                  .of(context)
                  .copyWith(color: colorScheme.onSurfaceVariant),
            ),
          ),
          if (state.phase != ConnectionPhase.connected)
            TextButton(
              onPressed: state.phase == ConnectionPhase.connecting
                  ? null
                  : state.connect,
              child: const Text('重试'),
            ),
        ],
      ),
    );
  }
}
