import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../protocol/models/models.dart';
import '../state/app_scope.dart';
import '../state/app_state.dart';
import '../ui/scaffold/scaffold.dart';
import '../ui/widgets/common.dart';

/// 设置页：外观、采样节奏、模块开关。
///
/// 语言项目前只有简体中文；文案仍走集中定义，不硬编码在控件里。
class SettingsPage extends StatefulWidget {
  const SettingsPage({super.key});

  @override
  State<SettingsPage> createState() => _SettingsPageState();
}

class _SettingsPageState extends State<SettingsPage> {
  bool _loaded = false;
  bool _busy = false;
  String? _notice;
  bool _noticeError = false;
  final TextEditingController _scale = TextEditingController();
  final TextEditingController _monitor = TextEditingController();
  final TextEditingController _sensor = TextEditingController();

  static const _themes = <(String, String)>[
    ('system', '跟随系统'),
    ('light', '浅色'),
    ('dark', '深色'),
  ];

  static const _accents = <(String, String)>[
    ('blue', '蓝'),
    ('teal', '青'),
    ('green', '绿'),
    ('amber', '琥珀'),
    ('red', '红'),
    ('purple', '紫'),
  ];

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    final state = AppStateScope.of(context);
    if (!_loaded && state.isConnected) {
      _loaded = true;
      _syncFrom(state.settings);
    }
  }

  @override
  void dispose() {
    _scale.dispose();
    _monitor.dispose();
    _sensor.dispose();
    super.dispose();
  }

  void _syncFrom(SettingsDto? settings) {
    if (settings == null) {
      return;
    }
    _scale.text = settings.uiScale?.toString() ?? '';
    _monitor.text = settings.monitorIntervalMs?.toString() ?? '';
    _sensor.text = settings.sensorIntervalMs?.toString() ?? '';
  }

  Future<void> _patch(SettingsPatch patch) async {
    final state = AppStateScope.of(context);
    setState(() => _busy = true);
    try {
      await state.updateSettings(patch);
      _ok('设置已保存');
    } catch (error) {
      if (!mounted) {
        return;
      }
      setState(() {
        _noticeError = true;
        _notice = error.toString();
      });
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  void _ok(String message) {
    if (!mounted) {
      return;
    }
    setState(() {
      _noticeError = false;
      _notice = message;
    });
  }

  @override
  Widget build(BuildContext context) {
    final state = AppStateScope.of(context);
    final settings = state.settings;
    return Scaffold(
      title: '设置',
      isLoading: _busy,
      body: CustomScrollView(
        slivers: [
          SliverPadding(
            padding: const EdgeInsets.fromLTRB(20, 8, 20, 20),
            sliver: SliverList.list(
              children: [
                if (_notice != null)
                  NoticeBar(
                    message: _notice!,
                    isError: _noticeError,
                    onDismiss: () => setState(() => _notice = null),
                  ),
                if (!state.isConnected)
                  const EmptyHint(text: '未连接代理：设置需要 Agent 在线。')
                else ...[
                  _appearanceCard(settings),
                  const SizedBox(height: 16),
                  _samplingCard(settings),
                  const SizedBox(height: 16),
                  _modulesCard(state),
                ],
              ],
            ),
          ),
        ],
      ),
    );
  }

  Widget _appearanceCard(SettingsDto? settings) {
    return SectionCard(
      title: '外观',
      subtitle: '语言：${settings?.language ?? 'zh'}（本阶段只提供简体中文）',
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          _row(
            '主题',
            SegmentedControl<String>(
              segments: _themes,
              value: settings?.theme ?? 'system',
              onChanged: _busy
                  ? (_) {}
                  : (value) => _patch(SettingsPatch(theme: value)),
            ),
          ),
          const SizedBox(height: 12),
          _row(
            '强调色',
            SegmentedControl<String>(
              segments: _accents,
              value: settings?.accent ?? 'blue',
              onChanged: _busy
                  ? (_) {}
                  : (value) => _patch(SettingsPatch(accent: value)),
            ),
          ),
          const SizedBox(height: 12),
          _row(
            '界面缩放',
            Row(
              children: [
                NumberField(controller: _scale, width: 100, hint: '1.0'),
                const SizedBox(width: 8),
                FilledButton(
                  onPressed: _busy
                      ? null
                      : () {
                          final value = double.tryParse(_scale.text.trim());
                          if (value == null) {
                            setState(() {
                              _noticeError = true;
                              _notice = '缩放需要数字，如 1.0';
                            });
                            return;
                          }
                          _patch(SettingsPatch(uiScale: value));
                        },
                  child: const Text('应用'),
                ),
              ],
            ),
          ),
        ],
      ),
    );
  }

  Widget _samplingCard(SettingsDto? settings) {
    return SectionCard(
      title: '采样节奏',
      subtitle:
          '当前 ${settings?.monitorIntervalMs ?? '—'} ms / 传感器 ${settings?.sensorIntervalMs ?? '—'} ms',
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          _row(
            '监控间隔 (ms)',
            NumberField(controller: _monitor, width: 120),
          ),
          const SizedBox(height: 12),
          _row(
            '传感器间隔 (ms)',
            NumberField(controller: _sensor, width: 120),
          ),
          const SizedBox(height: 12),
          Row(
            children: [
              FilledButton(
                onPressed: _busy
                    ? null
                    : () => _patch(
                        SettingsPatch(
                          monitorIntervalMs: parseIntOrNull(_monitor.text),
                          sensorIntervalMs: parseIntOrNull(_sensor.text),
                        ),
                      ),
                child: const Text('保存并重新订阅'),
              ),
              const SizedBox(width: 8),
              Text(
                '间隔会被服务端抬到下限，实际值以返回为准。',
                style: AppTextStyle.caption2.of(
                  context,
                ).copyWith(color: context.colorScheme.onSurfaceVariant),
              ),
            ],
          ),
        ],
      ),
    );
  }

  Widget _modulesCard(AppState state) {
    final modules = state.modules;
    return SectionCard(
      title: '模块',
      subtitle: '${modules.length} 个 · 可选模块可单独开关',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : state.refreshOverview,
          child: const Text('刷新'),
        ),
      ],
      child: modules.isEmpty
          ? const EmptyHint(text: '没有模块。')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (final module in modules)
                  Padding(
                    padding: const EdgeInsets.symmetric(vertical: 4),
                    child: Row(
                      children: [
                        SizedBox(
                          width: 220,
                          child: Text(
                            module.name ?? module.id ?? '—',
                            style: AppTextStyle.footnote.of(context),
                          ),
                        ),
                        SizedBox(
                          width: 100,
                          child: Text(
                            module.state ?? '—',
                            style: AppTextStyle.caption1.of(context).copyWith(
                              color: context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        Expanded(
                          child: Text(
                            module.detail ?? '',
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            style: AppTextStyle.caption2.of(context).copyWith(
                              color: context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        if (module.optional == true)
                          OutlinedButton(
                            onPressed: _busy || module.id == null
                                ? null
                                : () async {
                                    final client = state.client;
                                    if (client == null) {
                                      return;
                                    }
                                    setState(() => _busy = true);
                                    try {
                                      if (module.enabled == true) {
                                        await client.disableModule(module.id!);
                                      } else {
                                        await client.enableModule(module.id!);
                                      }
                                      await state.refreshOverview();
                                      _ok('模块 ${module.name} 已切换');
                                    } catch (error) {
                                      if (mounted) {
                                        setState(() {
                                          _noticeError = true;
                                          _notice = error.toString();
                                        });
                                      }
                                    } finally {
                                      if (mounted) {
                                        setState(() => _busy = false);
                                      }
                                    }
                                  },
                            child: Text(
                              module.enabled == true ? '停用' : '启用',
                            ),
                          ),
                      ],
                    ),
                  ),
              ],
            ),
    );
  }

  Widget _row(String label, Widget child) {
    return Row(
      crossAxisAlignment: CrossAxisAlignment.center,
      children: [
        SizedBox(
          width: 150,
          child: Text(
            label,
            style: AppTextStyle.footnote.of(
              context,
            ).copyWith(color: context.colorScheme.onSurfaceVariant),
          ),
        ),
        child,
      ],
    );
  }
}
