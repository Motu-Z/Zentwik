import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../protocol/models/models.dart';
import '../state/app_scope.dart';
import '../state/app_state.dart';
import '../ui/scaffold/scaffold.dart';
import '../ui/widgets/common.dart';

/// 设置页：外观、采样、启动与关闭、提示、启动护栏、旧版导入、模块。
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

  BootGuardStatusDto? _guard;
  LegacyImportResultDto? _importResult;
  final TextEditingController _scale = TextEditingController();
  final TextEditingController _monitor = TextEditingController();
  final TextEditingController _sensor = TextEditingController();
  final TextEditingController _toast = TextEditingController();
  final TextEditingController _legacyDir = TextEditingController();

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

  static const _startups = <(String, String)>[
    (SettingsValues.startupNone, '不开机自启'),
    (SettingsValues.startupServiceOnly, '仅服务'),
    (SettingsValues.startupServiceTray, '服务 + 托盘'),
    (SettingsValues.startupServiceWindow, '服务 + 主窗口'),
  ];

  static const _closeBehaviors = <(String, String)>[
    (SettingsValues.closeExit, '退出程序'),
    (SettingsValues.closeTray, '最小化到托盘'),
    (SettingsValues.closeWorkerOnly, '只关窗口'),
  ];

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    final state = AppStateScope.of(context);
    if (!_loaded && state.isConnected) {
      _loaded = true;
      _syncFrom(state.settings);
      _loadGuard();
    }
  }

  @override
  void dispose() {
    _scale.dispose();
    _monitor.dispose();
    _sensor.dispose();
    _toast.dispose();
    _legacyDir.dispose();
    super.dispose();
  }

  void _syncFrom(SettingsDto? settings) {
    if (settings == null) {
      return;
    }
    _scale.text = settings.uiScale?.toString() ?? '';
    _monitor.text = settings.monitorIntervalMs?.toString() ?? '';
    _sensor.text = settings.sensorIntervalMs?.toString() ?? '';
    _toast.text = settings.toastDurationSeconds?.toString() ?? '';
  }

  Future<void> _loadGuard() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    try {
      final guard = await client.bootGuard();
      if (mounted) {
        setState(() => _guard = guard);
      }
    } catch (error) {
      _fail(error);
    }
  }

  Future<void> _patch(SettingsPatch patch) async {
    final state = AppStateScope.of(context);
    setState(() => _busy = true);
    try {
      await state.updateSettings(patch);
      _ok('设置已保存');
      await _loadGuard();
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  void _fail(Object error) {
    if (!mounted) {
      return;
    }
    setState(() {
      _noticeError = true;
      _notice = error.toString();
    });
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
                  _startupCard(settings),
                  const SizedBox(height: 16),
                  _notifyCard(settings),
                  const SizedBox(height: 16),
                  _guardCard(),
                  const SizedBox(height: 16),
                  _legacyCard(),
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
                  onPressed: _busy ? null : _applyScale,
                  child: const Text('应用'),
                ),
              ],
            ),
          ),
          const SizedBox(height: 12),
          _switchRow(
            '显示提示文案',
            settings?.showHintText,
            (value) => _patch(SettingsPatch(showHintText: value)),
            hint: '关掉后界面只留标签与数值',
          ),
        ],
      ),
    );
  }

  void _applyScale() {
    final value = double.tryParse(_scale.text.trim());
    if (value == null) {
      setState(() {
        _noticeError = true;
        _notice = '缩放需要数字，如 1.0';
      });
      return;
    }
    _patch(SettingsPatch(uiScale: value));
  }

  Widget _samplingCard(SettingsDto? settings) {
    return SectionCard(
      title: '采样节奏',
      subtitle:
          '当前 ${settings?.monitorIntervalMs ?? '—'} ms / 传感器 ${settings?.sensorIntervalMs ?? '—'} ms',
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          _row('监控间隔 (ms)', NumberField(controller: _monitor, width: 120)),
          const SizedBox(height: 12),
          _row('传感器间隔 (ms)', NumberField(controller: _sensor, width: 120)),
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

  Widget _startupCard(SettingsDto? settings) {
    return SectionCard(
      title: '启动与关闭',
      subtitle: '开机自启与关闭窗口的行为，改完立即生效',
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          _row(
            '开机自启',
            SegmentedControl<String>(
              segments: _startups,
              value: settings?.startup ?? SettingsValues.startupServiceTray,
              onChanged: _busy
                  ? (_) {}
                  : (value) => _patch(SettingsPatch(startup: value)),
            ),
          ),
          const SizedBox(height: 12),
          _row(
            '关闭窗口',
            SegmentedControl<String>(
              segments: _closeBehaviors,
              value: settings?.closeBehavior ?? SettingsValues.closeTray,
              onChanged: _busy
                  ? (_) {}
                  : (value) => _patch(SettingsPatch(closeBehavior: value)),
            ),
          ),
          const SizedBox(height: 12),
          _switchRow(
            '启动时自动应用调校',
            settings?.autoApplyTuning,
            (value) => _patch(SettingsPatch(autoApplyTuning: value)),
            hint: '关掉后开机不写硬件，只在手动点「应用」时生效',
          ),
          _switchRow(
            '智能防砖',
            settings?.smartAntiBrick,
            (value) => _patch(SettingsPatch(smartAntiBrick: value)),
            hint: '连续失败达到上限后停手，避免反复写坏',
          ),
          _switchRow(
            '休眠感知',
            settings?.smartHibernateAware,
            (value) => _patch(SettingsPatch(smartHibernateAware: value)),
            hint: '睡眠唤醒后重新核对调校',
          ),
          _switchRow(
            '持续监视进程',
            settings?.watchProcesses,
            (value) => _patch(SettingsPatch(watchProcesses: value)),
            hint: '按调度规则持续匹配进程，关掉只在下发时生效',
          ),
        ],
      ),
    );
  }

  Widget _notifyCard(SettingsDto? settings) {
    return SectionCard(
      title: '提示与反馈',
      subtitle: '托盘与气泡行为',
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          _row(
            '提示时长 (秒)',
            Row(
              children: [
                NumberField(controller: _toast, width: 100, hint: '3'),
                const SizedBox(width: 8),
                FilledButton(
                  onPressed: _busy
                      ? null
                      : () => _patch(
                          SettingsPatch(
                            toastDurationSeconds: parseIntOrNull(_toast.text),
                          ),
                        ),
                  child: const Text('应用'),
                ),
              ],
            ),
          ),
          const SizedBox(height: 12),
          _switchRow(
            '错误气泡',
            settings?.errorBubble,
            (value) => _patch(SettingsPatch(errorBubble: value)),
            hint: '失败时弹气泡；关掉只在日志与账本里留痕',
          ),
          _switchRow(
            '托盘成功提示',
            settings?.notifyOnTraySuccess,
            (value) => _patch(SettingsPatch(notifyOnTraySuccess: value)),
          ),
        ],
      ),
    );
  }

  Widget _guardCard() {
    final guard = _guard;
    return SectionCard(
      title: '启动护栏',
      subtitle: guard == null
          ? '未读取'
          : '连续失败 ${guard.counter}${guard.blocked == true ? ' · 已停手' : ''}',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : _loadGuard,
          child: const Text('刷新'),
        ),
        FilledButton(
          onPressed: _busy ? null : _applySavedTuning,
          child: const Text('应用已保存调校'),
        ),
      ],
      child: guard == null
          ? const EmptyHint(text: '读取中…')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                KeyValueRow(label: '失败计数', value: guard.counter),
                KeyValueRow(
                  label: '上次尝试',
                  value: guard.lastAttemptAt?.toLocal().toString() ?? '从未',
                ),
                KeyValueRow(
                  label: '停手时间',
                  value: guard.blockedAt?.toLocal().toString() ?? '未停手',
                ),
                KeyValueRow(
                  label: '上次执行',
                  value: guard.lastRunExecuted == true
                      ? '已执行：${guard.lastRunPlans.join('、')}'
                      : (guard.lastRunReason ?? '未执行'),
                ),
                const SizedBox(height: 6),
                Text(
                  '「应用已保存调校」绕过自动应用开关，成功后计数清零。',
                  style: AppTextStyle.caption2.of(
                    context,
                  ).copyWith(color: context.colorScheme.onSurfaceVariant),
                ),
              ],
            ),
    );
  }

  Future<void> _applySavedTuning() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final guard = await client.applySavedTuning();
      if (!mounted) {
        return;
      }
      setState(() => _guard = guard);
      _ok('已应用：${guard.lastRunReason ?? '完成'}（计数 ${guard.counter}）');
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Widget _legacyCard() {
    final result = _importResult;
    return SectionCard(
      title: '导入旧版数据',
      subtitle: '读旧版 Zentwik 的方案、场景、掩码与设置；目录留空用默认位置',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : () => _importLegacy(dryRun: true),
          child: const Text('试运行'),
        ),
        FilledButton(
          onPressed: _busy ? null : () => _importLegacy(dryRun: false),
          child: const Text('导入'),
        ),
      ],
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          SizedBox(
            width: 420,
            child: TextField(
              controller: _legacyDir,
              decoration: const InputDecoration(
                hintText: r'如 C:\Users\你\AppData\Roaming\Zentwik',
              ),
            ),
          ),
          const SizedBox(height: 12),
          if (result == null)
            const EmptyHint(text: '先试运行看统计，确认无误再导入。')
          else ...[
            KeyValueRow(
              label: result.dryRun == true ? '试运行结果' : '导入结果',
              value: result.summary,
            ),
            KeyValueRow(label: '来源目录', value: result.directory ?? '—'),
            if (result.planNames.isNotEmpty)
              KeyValueRow(label: '方案', value: result.planNames.join('、')),
            if (result.skipped.isNotEmpty)
              KeyValueRow(label: '跳过', value: result.skipped.join('；')),
            if (result.warnings.isNotEmpty)
              KeyValueRow(label: '警告', value: result.warnings.join('；')),
          ],
        ],
      ),
    );
  }

  Future<void> _importLegacy({required bool dryRun}) async {
    final state = AppStateScope.of(context);
    final client = state.client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final result = await client.importLegacy(
        LegacyImportRequest(directory: _legacyDir.text, dryRun: dryRun),
      );
      if (!mounted) {
        return;
      }
      setState(() => _importResult = result);
      _ok(
        dryRun ? '试运行：${result.summary}（未落盘）' : '已导入：${result.summary}',
      );
      if (!dryRun) {
        await state.refreshOverview();
      }
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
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
                                : () => _toggleModule(state, module),
                            child: Text(module.enabled == true ? '停用' : '启用'),
                          ),
                      ],
                    ),
                  ),
              ],
            ),
    );
  }

  Future<void> _toggleModule(AppState state, ModuleDto module) async {
    final client = state.client;
    if (client == null || module.id == null) {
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
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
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

  Widget _switchRow(
    String label,
    bool? value,
    ValueChanged<bool> onChanged, {
    String? hint,
  }) {
    return Padding(
      padding: const EdgeInsets.symmetric(vertical: 4),
      child: Row(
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
          Switch(
            value: value == true,
            onChanged: _busy ? null : onChanged,
            semanticLabel: label,
          ),
          if (hint != null) ...[
            const SizedBox(width: 12),
            Expanded(
              child: Text(
                hint,
                style: AppTextStyle.caption2.of(
                  context,
                ).copyWith(color: context.colorScheme.onSurfaceVariant),
              ),
            ),
          ],
        ],
      ),
    );
  }
}
