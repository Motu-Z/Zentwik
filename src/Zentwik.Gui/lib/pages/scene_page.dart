import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../protocol/client.dart';
import '../protocol/errors.dart';
import '../protocol/models/models.dart';
import '../state/app_scope.dart';
import '../ui/scaffold/scaffold.dart';
import '../ui/widgets/common.dart';

/// 一行触发器：`kind` 决定 `argument` 的含义。
class _TriggerRow {
  _TriggerRow({required this.kind, String argument = ''})
    : controller = TextEditingController(text: argument);

  String kind;
  final TextEditingController controller;

  bool get needsArgument => kind != 'manual';

  Map<String, Object?> toJson() => {
    'kind': kind,
    if (needsArgument) 'argument': controller.text.trim(),
  };

  void dispose() => controller.dispose();
}

/// 场景页：列表 / 激活 / 停用 / 删除 / 新建，含四类触发器与关联方案。
///
/// 触发器语义（见 `SceneTriggerKinds`）：`process` 与 `powerSource` 是持续条件，
/// `processExited` 是边沿条件，命中后场景保持生效。
class ScenePage extends StatefulWidget {
  const ScenePage({super.key});

  @override
  State<ScenePage> createState() => _ScenePageState();
}

class _ScenePageState extends State<ScenePage> {
  static const _triggerKinds = <(String, String)>[
    ('manual', '手动'),
    ('process', '进程运行'),
    ('processExited', '进程退出'),
    ('powerSource', '电源类型'),
  ];

  bool _loaded = false;
  bool _busy = false;
  String? _notice;
  bool _noticeError = false;
  List<SceneSummaryDto> _scenes = const [];
  List<PlanSummaryDto> _plans = const [];
  SceneSummaryDto? _selected;
  final List<_TriggerRow> _triggers = [
    _TriggerRow(kind: 'manual'),
  ];
  bool _enabled = true;
  bool _restoreOnExit = true;
  final TextEditingController _name = TextEditingController();
  final TextEditingController _priority = TextEditingController(text: '0');
  final TextEditingController _planIds = TextEditingController();

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    final state = AppStateScope.of(context);
    if (!_loaded && state.isConnected) {
      _loaded = true;
      _reload();
    }
  }

  @override
  void dispose() {
    for (final trigger in _triggers) {
      trigger.dispose();
    }
    _name.dispose();
    _priority.dispose();
    _planIds.dispose();
    super.dispose();
  }

  Future<void> _reload() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final scenes = await client.listScenes();
      final plans = await client.listPlans();
      if (!mounted) {
        return;
      }
      setState(() {
        _scenes = scenes;
        _plans = plans;
        if (_selected != null) {
          _selected = scenes
              .where((scene) => scene.id == _selected!.id)
              .firstOrNull;
        }
      });
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Future<void> _select(SceneSummaryDto scene) async {
    setState(() => _selected = scene);
    final client = AppStateScope.of(context).client;
    if (client == null || scene.id == null) {
      return;
    }
    try {
      final detail = await client.getScene(scene.id!);
      if (!mounted) {
        return;
      }
      setState(() {
        _name.text = scene.name ?? '';
        _priority.text = (scene.priority ?? 0).toString();
        _enabled = scene.enabled ?? true;
        _restoreOnExit = detail['restoreOnExit'] != false;
        _planIds.text = scene.targetPlanIds.join(', ');
        _replaceTriggers(detail['triggers']);
      });
    } catch (error) {
      _fail(error);
    }
  }

  void _replaceTriggers(Object? raw) {
    for (final trigger in _triggers) {
      trigger.dispose();
    }
    _triggers.clear();
    if (raw is List && raw.isNotEmpty) {
      for (final item in raw.whereType<Map<String, Object?>>()) {
        _triggers.add(
          _TriggerRow(
            kind: item['kind'] as String? ?? 'manual',
            argument: item['argument'] as String? ?? '',
          ),
        );
      }
    }
    if (_triggers.isEmpty) {
      _triggers.add(_TriggerRow(kind: 'manual'));
    }
  }

  Future<void> _run(Future<String> Function(ProtocolClient client) action) async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final message = await action(client);
      _ok(message);
      await _reload();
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
      _notice = error is ProtocolException
          ? '${error.userMessage}：${error.detail ?? ''}（${error.code}）'
          : error.toString();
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
    return Scaffold(
      title: '场景',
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
                  const EmptyHint(text: '未连接代理：场景需要 Agent 在线。')
                else ...[
                  _listCard(),
                  const SizedBox(height: 16),
                  _editorCard(),
                ],
              ],
            ),
          ),
        ],
      ),
    );
  }

  Widget _listCard() {
    return SectionCard(
      title: '场景',
      subtitle:
          '${_scenes.length} 个 · 活动 ${_scenes.where((scene) => scene.active == true).length} 个',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : _reload,
          child: const Text('刷新'),
        ),
        OutlinedButton(
          onPressed: _busy
              ? null
              : () => _run((client) async {
                  final result = await client.deactivateScene();
                  return '已停用：${result.outcome}';
                }),
          child: const Text('停用全部'),
        ),
      ],
      child: _scenes.isEmpty
          ? const EmptyHint(text: '还没有场景。')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (final scene in _scenes)
                  GestureDetector(
                    behavior: HitTestBehavior.opaque,
                    onTap: _busy ? null : () => _select(scene),
                    child: Container(
                      padding: const EdgeInsets.symmetric(
                        vertical: 6,
                        horizontal: 4,
                      ),
                      decoration: BoxDecoration(
                        color: scene.id == _selected?.id
                            ? context.colorScheme.primary.withValues(
                                alpha: 0.12,
                              )
                            : null,
                        borderRadius: BorderRadius.circular(6),
                      ),
                      child: Row(
                        children: [
                          SizedBox(
                            width: 24,
                            child: scene.active == true
                                ? Text(
                                    '●',
                                    style: TextStyle(
                                      color: context.colorScheme.primary,
                                    ),
                                  )
                                : null,
                          ),
                          SizedBox(
                            width: 200,
                            child: Text(
                              scene.displayName,
                              style: AppTextStyle.footnote.of(context),
                            ),
                          ),
                          SizedBox(
                            width: 60,
                            child: Text(
                              'P${scene.priority ?? 0}',
                              style: AppTextStyle.caption1.of(context).copyWith(
                                color: context.colorScheme.onSurfaceVariant,
                              ),
                            ),
                          ),
                          SizedBox(
                            width: 60,
                            child: Text(
                              scene.enabled == true ? '启用' : '停用',
                              style: AppTextStyle.caption1.of(context).copyWith(
                                color: context.colorScheme.onSurfaceVariant,
                              ),
                            ),
                          ),
                          Expanded(
                            child: Text(
                              scene.targetPlanIds.isEmpty
                                  ? '无关联方案'
                                  : scene.targetPlanIds.join(', '),
                              maxLines: 1,
                              overflow: TextOverflow.ellipsis,
                              style: AppTextStyle.caption1.of(context).copyWith(
                                color: context.colorScheme.onSurfaceVariant,
                              ),
                            ),
                          ),
                          OutlinedButton(
                            onPressed: _busy || scene.id == null
                                ? null
                                : () => _run((client) async {
                                    final result = await client.activateScene(
                                      scene.id!,
                                    );
                                    return '已激活 ${scene.displayName}：${result.outcome}';
                                  }),
                            child: const Text('激活'),
                          ),
                          const SizedBox(width: 8),
                          TextButton(
                            onPressed: _busy || scene.id == null
                                ? null
                                : () => _run((client) async {
                                    await client.deleteScene(scene.id!);
                                    return '已删除 ${scene.displayName}';
                                  }),
                            child: const Text('删除'),
                          ),
                        ],
                      ),
                    ),
                  ),
              ],
            ),
    );
  }

  Widget _editorCard() {
    return SectionCard(
      title: _selected == null ? '新建场景' : '编辑 ${_selected!.displayName}',
      subtitle: '触发器决定什么时候切；动作 = 关联方案',
      actions: [
        FilledButton(
          onPressed: _busy ? null : _save,
          child: Text(_selected == null ? '新建' : '保存'),
        ),
      ],
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Wrap(
            spacing: 12,
            runSpacing: 8,
            children: [
              _labeled(
                '名字',
                SizedBox(
                  width: 220,
                  child: TextField(
                    controller: _name,
                    decoration: const InputDecoration(hintText: '如 游戏'),
                  ),
                ),
              ),
              _labeled('优先级', NumberField(controller: _priority, width: 90)),
              _labeled(
                '关联方案 ID（逗号分隔）',
                SizedBox(
                  width: 320,
                  child: TextField(
                    controller: _planIds,
                    decoration: const InputDecoration(
                      hintText: 'plan-id-1, plan-id-2',
                    ),
                  ),
                ),
              ),
            ],
          ),
          const SizedBox(height: 16),
          Row(
            children: [
              Text('触发器', style: AppTextStyle.headline.of(context)),
              const SizedBox(width: 8),
              Text(
                'process / powerSource 为持续条件，processExited 为边沿条件',
                style: AppTextStyle.caption2.of(context).copyWith(
                  color: context.colorScheme.onSurfaceVariant,
                ),
              ),
              const Spacer(),
              OutlinedButton(
                onPressed: _busy ? null : _addTrigger,
                child: const Text('添加'),
              ),
            ],
          ),
          const SizedBox(height: 8),
          for (var index = 0; index < _triggers.length; index++)
            _triggerRow(index),
          const SizedBox(height: 12),
          Wrap(
            spacing: 24,
            runSpacing: 8,
            children: [
              _switchRow(
                '启用',
                _enabled,
                (value) => setState(() => _enabled = value),
              ),
              _switchRow(
                '退出时回退',
                _restoreOnExit,
                (value) => setState(() => _restoreOnExit = value),
                hint: '只回退本场景写入且仍归本场景所有的对象',
              ),
            ],
          ),
          const SizedBox(height: 8),
          Text(
            _plans.isEmpty
                ? '还没有方案可关联：先在方案页新建。'
                : '可用方案：${_plans.map((plan) => '${plan.displayName}(${plan.id})').join(' · ')}',
            style: AppTextStyle.caption2.of(context).copyWith(
              color: context.colorScheme.onSurfaceVariant,
            ),
          ),
        ],
      ),
    );
  }

  Widget _triggerRow(int index) {
    final trigger = _triggers[index];
    final hint = switch (trigger.kind) {
      'process' || 'processExited' => '进程名，如 game.exe',
      'powerSource' => 'ac 或 dc',
      _ => '手动触发不需要参数',
    };
    return Padding(
      padding: const EdgeInsets.only(bottom: 8),
      child: Row(
        children: [
          SegmentedControl<String>(
            segments: _triggerKinds,
            value: trigger.kind,
            onChanged: _busy
                ? (_) {}
                : (value) => setState(() => trigger.kind = value),
          ),
          const SizedBox(width: 12),
          SizedBox(
            width: 240,
            child: TextField(
              controller: trigger.controller,
              enabled: trigger.needsArgument && !_busy,
              decoration: InputDecoration(hintText: hint),
            ),
          ),
          const SizedBox(width: 8),
          TextButton(
            onPressed: _busy || _triggers.length <= 1
                ? null
                : () => setState(() {
                    final removed = _triggers.removeAt(index);
                    removed.dispose();
                  }),
            child: const Text('移除'),
          ),
        ],
      ),
    );
  }

  void _addTrigger() {
    setState(() => _triggers.add(_TriggerRow(kind: 'process')));
  }

  Widget _labeled(String label, Widget child) {
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Text(
          label,
          style: AppTextStyle.caption2.of(
            context,
          ).copyWith(color: context.colorScheme.onSurfaceVariant),
        ),
        const SizedBox(height: 4),
        child,
      ],
    );
  }

  Widget _switchRow(
    String label,
    bool value,
    ValueChanged<bool> onChanged, {
    String? hint,
  }) {
    return Row(
      mainAxisSize: MainAxisSize.min,
      children: [
        Text(
          label,
          style: AppTextStyle.footnote.of(
            context,
          ).copyWith(color: context.colorScheme.onSurfaceVariant),
        ),
        const SizedBox(width: 8),
        Switch(
          value: value,
          onChanged: _busy ? null : onChanged,
          semanticLabel: label,
        ),
        if (hint != null) ...[
          const SizedBox(width: 8),
          Text(
            hint,
            style: AppTextStyle.caption2.of(
              context,
            ).copyWith(color: context.colorScheme.onSurfaceVariant),
          ),
        ],
      ],
    );
  }

  Future<void> _save() async {
    final name = _name.text.trim();
    if (name.isEmpty) {
      _ok('名字不能为空。');
      return;
    }
    final ids = _planIds.text
        .split(',')
        .map((item) => item.trim())
        .where((item) => item.isNotEmpty)
        .toList(growable: false);
    final priority = parseIntOrNull(_priority.text) ?? 0;

    // 需要参数却没填的触发器直接拦下：发到服务端只会得到一条含糊的 scene.invalid。
    for (final trigger in _triggers) {
      if (trigger.needsArgument && trigger.controller.text.trim().isEmpty) {
        setState(() {
          _noticeError = true;
          _notice = '「${_kindLabel(trigger.kind)}」需要填写参数。';
        });
        return;
      }
    }

    await _run((client) async {
      final id =
          _selected?.id ?? 'scene-${DateTime.now().millisecondsSinceEpoch}';
      final payload = <String, Object?>{
        'id': id,
        'name': name,
        'priority': priority,
        'enabled': _enabled,
        'triggers': [
          for (final trigger in _triggers) trigger.toJson(),
        ],
        'actions': [
          for (final planId in ids) {'planId': planId},
        ],
        'restoreOnExit': _restoreOnExit,
      };
      final saved = await client.saveScene(payload);
      final savedId = saved['id'] ?? id;
      return '已保存场景 $savedId（${_triggers.length} 个触发器，${ids.length} 个动作）';
    });
  }

  String _kindLabel(String kind) => switch (kind) {
    'process' => '进程运行',
    'processExited' => '进程退出',
    'powerSource' => '电源类型',
    _ => '手动',
  };
}
