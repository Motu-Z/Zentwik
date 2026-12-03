import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../protocol/client.dart';
import '../protocol/errors.dart';
import '../protocol/models/models.dart';
import '../state/app_scope.dart';
import '../ui/scaffold/scaffold.dart';
import '../ui/widgets/common.dart';

/// 场景页：列表 / 激活 / 停用 / 删除 / 新建。
///
/// 场景是跨方案协调机制，不是第四种方案；页面只提交 `triggers` 与 `actions`。
class ScenePage extends StatefulWidget {
  const ScenePage({super.key});

  @override
  State<ScenePage> createState() => _ScenePageState();
}

class _ScenePageState extends State<ScenePage> {
  bool _loaded = false;
  bool _busy = false;
  String? _notice;
  bool _noticeError = false;
  List<SceneSummaryDto> _scenes = const [];
  List<PlanSummaryDto> _plans = const [];
  SceneSummaryDto? _selected;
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

  void _select(SceneSummaryDto scene) {
    setState(() {
      _selected = scene;
      _name.text = scene.name ?? '';
      _priority.text = (scene.priority ?? 0).toString();
      _planIds.text = scene.targetPlanIds.join(', ');
    });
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
                            width: 220,
                            child: Text(
                              scene.displayName,
                              style: AppTextStyle.footnote.of(context),
                            ),
                          ),
                          SizedBox(
                            width: 70,
                            child: Text(
                              'P${scene.priority ?? 0}',
                              style: AppTextStyle.caption1.of(context).copyWith(
                                color: context.colorScheme.onSurfaceVariant,
                              ),
                            ),
                          ),
                          SizedBox(
                            width: 70,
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
      subtitle: '动作 = 关联方案 ID；触发器固定为 manual，自动触发下一阶段再接',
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
              Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text('名字', style: _labelStyle(context)),
                  const SizedBox(height: 4),
                  SizedBox(
                    width: 240,
                    child: TextField(
                      controller: _name,
                      decoration: const InputDecoration(hintText: '如 游戏'),
                    ),
                  ),
                ],
              ),
              Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text('优先级', style: _labelStyle(context)),
                  const SizedBox(height: 4),
                  NumberField(controller: _priority, width: 100),
                ],
              ),
              Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Text('关联方案 ID（逗号分隔）', style: _labelStyle(context)),
                  const SizedBox(height: 4),
                  SizedBox(
                    width: 320,
                    child: TextField(
                      controller: _planIds,
                      decoration: const InputDecoration(hintText: 'plan-id-1, plan-id-2'),
                    ),
                  ),
                ],
              ),
            ],
          ),
          const SizedBox(height: 12),
          Text(
            _plans.isEmpty
                ? '还没有方案可关联：先在调校页写入并保存方案。'
                : '可用方案：${_plans.map((plan) => '${plan.displayName}(${plan.id})').join(' · ')}',
            style: AppTextStyle.caption2.of(
              context,
            ).copyWith(color: context.colorScheme.onSurfaceVariant),
          ),
        ],
      ),
    );
  }

  TextStyle _labelStyle(BuildContext context) => AppTextStyle.caption2
      .of(context)
      .copyWith(color: context.colorScheme.onSurfaceVariant);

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

    await _run((client) async {
      final id = _selected?.id ?? 'scene-${DateTime.now().millisecondsSinceEpoch}';
      final payload = <String, Object?>{
        'id': id,
        'name': name,
        'priority': priority,
        'enabled': true,
        'triggers': [
          {'kind': 'manual'},
        ],
        'actions': [
          for (final planId in ids) {'planId': planId},
        ],
        'restoreOnExit': true,
      };
      final saved = await client.saveScene(payload);
      final savedId = saved['id'] ?? id;
      return '已保存场景 $savedId（${ids.length} 个动作）';
    });
  }
}
