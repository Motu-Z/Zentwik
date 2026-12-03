import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../protocol/client.dart';
import '../protocol/errors.dart';
import '../protocol/models/models.dart';
import '../state/app_scope.dart';
import '../ui/scaffold/scaffold.dart';
import '../ui/widgets/common.dart';

/// 方案页：列表 / 新建 / 查看 / 应用 / 回退 / 删除。
///
/// 方案是多态对象（`planType` 判别），新建时按类型给最小合法骨架，
/// 具体参数仍在调校页直写；这里负责把方案纳入可复用、可回退的持久化路径。
class PlanPage extends StatefulWidget {
  const PlanPage({super.key});

  @override
  State<PlanPage> createState() => _PlanPageState();
}

class _PlanPageState extends State<PlanPage> {
  static const _kinds = <(String, String)>[
    ('cpuTuning', 'CPU 调校'),
    ('power', '电源'),
    ('scheduling', '调度'),
  ];

  bool _loaded = false;
  bool _busy = false;
  String? _notice;
  bool _noticeError = false;

  List<PlanSummaryDto> _plans = const [];
  PlanSummaryDto? _selected;
  Map<String, Object?>? _detail;
  bool _allowRaise = false;

  final TextEditingController _name = TextEditingController();
  String _kind = 'cpuTuning';
  bool _seedFromTuning = true;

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
    super.dispose();
  }

  Future<void> _reload() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final plans = await client.listPlans();
      if (!mounted) {
        return;
      }
      setState(() {
        _plans = plans;
        if (_selected != null) {
          _selected = plans
              .where((plan) => plan.id == _selected!.id)
              .firstOrNull;
        }
      });
      final selected = _selected;
      if (selected?.id != null) {
        await _loadDetail(selected!.id!);
      }
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Future<void> _loadDetail(String id) async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    try {
      final detail = await client.getPlan(id);
      if (mounted) {
        setState(() => _detail = detail);
      }
    } catch (error) {
      _fail(error);
    }
  }

  Future<void> _select(PlanSummaryDto plan) async {
    setState(() => _selected = plan);
    if (plan.id != null) {
      await _loadDetail(plan.id!);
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

  Future<void> _create() async {
    final client = AppStateScope.of(context).client;
    final name = _name.text.trim();
    if (client == null) {
      return;
    }
    if (name.isEmpty) {
      _ok('方案名称不能为空。');
      return;
    }

    setState(() => _busy = true);
    try {
      final id = 'plan-${DateTime.now().millisecondsSinceEpoch}';
      final payload = <String, Object?>{
        'planType': _kind,
        'id': id,
        'name': name,
      };

      if (_kind == 'cpuTuning') {
        payload['cores'] = _seedFromTuning ? await _coresFromTuning(client) : [];
      } else if (_kind == 'power') {
        payload['settings'] = <Object?>[];
      } else {
        payload['rules'] = <Object?>[];
      }

      final saved = await client.savePlan(payload);
      final savedId = saved['id'] ?? id;
      _ok('已保存方案 $savedId（${saved['revision'] ?? 1} 版）');
      await _reload();
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  /// 用当前硬件读数做方案的起点：只取读到偏移的核，读不到就留空。
  Future<List<Object?>> _coresFromTuning(ProtocolClient client) async {
    try {
      final tuning = await client.readTuning();
      return [
        for (final core in tuning.cores)
          if (core.core != null && core.offset != null)
            {
              'coreIndex': core.core,
              if (core.ccd != null) 'ccdIndex': core.ccd,
              'offset': core.offset,
            },
      ];
    } catch (_) {
      return const [];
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

  @override
  Widget build(BuildContext context) {
    final state = AppStateScope.of(context);
    return Scaffold(
      title: '方案',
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
                  const EmptyHint(text: '未连接代理：方案管理需要 Agent 在线。')
                else ...[
                  _listCard(),
                  const SizedBox(height: 16),
                  _detailCard(),
                  const SizedBox(height: 16),
                  _createCard(),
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
      title: '方案列表',
      subtitle: '${_plans.length} 个 · 点击一行查看并操作',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : _reload,
          child: const Text('刷新'),
        ),
      ],
      child: _plans.isEmpty
          ? const EmptyHint(text: '还没有方案：用下面的表单新建，或从调校页直写后保存。')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (final plan in _plans)
                  GestureDetector(
                    behavior: HitTestBehavior.opaque,
                    onTap: _busy ? null : () => _select(plan),
                    child: Container(
                      padding: const EdgeInsets.symmetric(
                        vertical: 6,
                        horizontal: 4,
                      ),
                      decoration: BoxDecoration(
                        color: plan.id == _selected?.id
                            ? context.colorScheme.primary.withValues(
                                alpha: 0.12,
                              )
                            : null,
                        borderRadius: BorderRadius.circular(6),
                      ),
                      child: Row(
                        children: [
                          SizedBox(
                            width: 240,
                            child: Text(
                              plan.displayName,
                              style: AppTextStyle.footnote.of(context),
                            ),
                          ),
                          SizedBox(
                            width: 100,
                            child: Text(
                              _kindLabel(plan.kind),
                              style: AppTextStyle.caption1.of(context).copyWith(
                                color: context.colorScheme.onSurfaceVariant,
                              ),
                            ),
                          ),
                          SizedBox(
                            width: 70,
                            child: Text(
                              'v${plan.revision ?? 1}',
                              style: AppTextStyle.caption1.of(context).copyWith(
                                color: context.colorScheme.onSurfaceVariant,
                              ),
                            ),
                          ),
                          SizedBox(
                            width: 110,
                            child: Text(
                              plan.state ?? '—',
                              style: AppTextStyle.caption1.of(context),
                            ),
                          ),
                          Expanded(
                            child: Text(
                              plan.outcome ?? '',
                              maxLines: 1,
                              overflow: TextOverflow.ellipsis,
                              style: AppTextStyle.caption2.of(context).copyWith(
                                color: context.colorScheme.onSurfaceVariant,
                              ),
                            ),
                          ),
                          if (plan.persistsAcrossReboot == false)
                            Text(
                              '仅本次会话',
                              style: AppTextStyle.caption2.of(context).copyWith(
                                color: context.colorScheme.onSurfaceVariant,
                              ),
                            ),
                        ],
                      ),
                    ),
                  ),
              ],
            ),
    );
  }

  String _kindLabel(String? kind) => switch (kind) {
    'cpuTuning' => 'CPU 调校',
    'power' => '电源',
    'scheduling' => '调度',
    _ => kind ?? '—',
  };

  Widget _detailCard() {
    final plan = _selected;
    final detail = _detail;
    return SectionCard(
      title: '方案详情',
      subtitle: plan == null ? '先选中一行' : '${plan.displayName} · ${plan.id}',
      actions: [
        OutlinedButton(
          onPressed: plan == null || _busy
              ? null
              : () => _run((client) async {
                  final result = await client.applyPlan(
                    PlanApplyRequest(id: plan.id!, allowRaise: _allowRaise),
                  );
                  final mismatched = result.targets
                      .where((target) => !target.matched)
                      .length;
                  return '应用结果：${result.state ?? '未知'}'
                      '（${result.targets.length} 个目标，$mismatched 个未确认）'
                      '${result.outcome == null ? '' : ' · ${result.outcome}'}';
                }),
          child: const Text('应用'),
        ),
        OutlinedButton(
          onPressed: plan == null || _busy
              ? null
              : () => _run((client) async {
                  final result = await client.revertPlan(plan.id!);
                  return '已回退：${result.outcome ?? result.state ?? ''}';
                }),
          child: const Text('回退'),
        ),
        TextButton(
          onPressed: plan == null || _busy
              ? null
              : () => _run((client) async {
                  await client.deletePlan(plan.id!);
                  if (mounted) {
                    setState(() {
                      _selected = null;
                      _detail = null;
                    });
                  }
                  return '已删除 ${plan.displayName}';
                }),
          child: const Text('删除'),
        ),
      ],
      child: plan == null
          ? const EmptyHint(text: '选中一个方案后可以应用、回退或删除。')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                KeyValueRow(
                  label: '类型',
                  value: _kindLabel(plan.kind),
                ),
                KeyValueRow(
                  label: '状态 / 版本',
                  value: '${plan.state ?? '—'} · v${plan.revision ?? 1}',
                ),
                KeyValueRow(
                  label: '上次应用',
                  value: plan.appliedAt?.toLocal().toString() ?? '从未应用',
                ),
                KeyValueRow(
                  label: '重启后保留',
                  value: plan.persistsAcrossReboot == true ? '是' : '否',
                ),
                if (plan.outcome != null)
                  KeyValueRow(label: '结果', value: plan.outcome!),
                if (detail != null) ..._detailRows(detail),
                const SizedBox(height: 12),
                Row(
                  children: [
                    Text(
                      '允许抬升 TDC/EDC',
                      style: AppTextStyle.footnote.of(context).copyWith(
                        color: context.colorScheme.onSurfaceVariant,
                      ),
                    ),
                    const SizedBox(width: 12),
                    SegmentedControl<bool>(
                      segments: const [(false, '否'), (true, '是')],
                      value: _allowRaise,
                      onChanged: (value) => setState(() => _allowRaise = value),
                    ),
                    const SizedBox(width: 12),
                    Text(
                      '只对含功耗墙的方案有意义；抬升前请确认散热余量。',
                      style: AppTextStyle.caption2.of(context).copyWith(
                        color: context.colorScheme.onSurfaceVariant,
                      ),
                    ),
                  ],
                ),
              ],
            ),
    );
  }

  List<Widget> _detailRows(Map<String, Object?> detail) {
    final rows = <Widget>[];
    final cores = detail['cores'];
    if (cores is List) {
      rows.add(KeyValueRow(label: '单核条目', value: '${cores.length} 条'));
    }
    final ccd = detail['ccdOffsets'];
    if (ccd is Map) {
      rows.add(KeyValueRow(label: 'CCD 覆盖', value: '${ccd.length} 组'));
    }
    if (detail['defaultOffset'] != null) {
      rows.add(
        KeyValueRow(label: '默认 CO', value: '${detail['defaultOffset']}'),
      );
    }
    final settings = detail['settings'];
    if (settings is List) {
      rows.add(KeyValueRow(label: '电源设置项', value: '${settings.length} 项'));
    }
    final rules = detail['rules'];
    if (rules is List) {
      rows.add(KeyValueRow(label: '调度规则', value: '${rules.length} 条'));
    }
    if (detail['curveShaper'] != null) {
      rows.add(const KeyValueRow(label: 'Curve Shaper', value: '已配置'));
    }
    return rows;
  }

  Widget _createCard() {
    return SectionCard(
      title: '新建方案',
      subtitle: 'CPU 调校方案可选「以当前读数为起点」；其余类型建空骨架，参数后续再填',
      actions: [
        FilledButton(
          onPressed: _busy ? null : _create,
          child: const Text('保存'),
        ),
      ],
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Row(
            children: [
              SizedBox(
                width: 240,
                child: TextField(
                  controller: _name,
                  decoration: const InputDecoration(hintText: '方案名称'),
                ),
              ),
              const SizedBox(width: 12),
              SegmentedControl<String>(
                segments: _kinds,
                value: _kind,
                onChanged: (value) => setState(() => _kind = value),
              ),
            ],
          ),
          if (_kind == 'cpuTuning') ...[
            const SizedBox(height: 12),
            Row(
              children: [
                Text(
                  '以当前 CO 读数为起点',
                  style: AppTextStyle.footnote.of(context).copyWith(
                    color: context.colorScheme.onSurfaceVariant,
                  ),
                ),
                const SizedBox(width: 12),
                SegmentedControl<bool>(
                  segments: const [(true, '是'), (false, '否')],
                  value: _seedFromTuning,
                  onChanged: (value) =>
                      setState(() => _seedFromTuning = value),
                ),
              ],
            ),
          ],
        ],
      ),
    );
  }
}
