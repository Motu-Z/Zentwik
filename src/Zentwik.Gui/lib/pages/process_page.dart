import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../protocol/errors.dart';
import '../protocol/models/models.dart';
import '../state/app_scope.dart';
import '../ui/scaffold/scaffold.dart';
import '../ui/widgets/common.dart';

/// 进程页：只读枚举 + 单次下发（掩码 / 优先级 / CPU Sets）。
///
/// 下发必须回传列表里的 `startTicks`：PID 会被复用，只按 PID 写会打到别的进程。
class ProcessPage extends StatefulWidget {
  const ProcessPage({super.key});

  @override
  State<ProcessPage> createState() => _ProcessPageState();
}

class _ProcessPageState extends State<ProcessPage> {
  static const _priorities = <(String, String)>[
    ('', '不改'),
    ('idle', 'Idle'),
    ('below', 'BelowNormal'),
    ('normal', 'Normal'),
    ('above', 'AboveNormal'),
    ('high', 'High'),
  ];

  bool _loaded = false;
  bool _busy = false;
  String? _notice;
  bool _noticeError = false;
  String _filter = '';
  List<ProcessEntryDto> _processes = const [];
  ProcessEntryDto? _selected;
  final TextEditingController _mask = TextEditingController();
  final TextEditingController _cpuSets = TextEditingController();
  String _priority = '';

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
    _mask.dispose();
    _cpuSets.dispose();
    super.dispose();
  }

  Future<void> _reload() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final list = await client.listProcesses(selectedPid: _selected?.pid);
      if (!mounted) {
        return;
      }
      setState(() {
        _processes = list;
        if (_selected != null) {
          _selected = list
              .where((entry) => entry.pid == _selected!.pid)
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

  Future<void> _select(ProcessEntryDto entry) async {
    setState(() {
      _selected = entry;
      _mask.text = entry.affinity ?? '';
      _cpuSets.text = entry.cpuSets ?? '';
      _priority = '';
    });
    // 选中后单查一次，拿路径、CPU% 与当前亲和性。
    await _reload();
  }

  Future<void> _apply({bool clear = false}) async {
    final client = AppStateScope.of(context).client;
    final entry = _selected;
    if (client == null || entry == null) {
      return;
    }
    if (entry.startTicks == null) {
      setState(() {
        _noticeError = true;
        _notice = '这一行没有 startTicks，服务端无法确认进程身份，拒绝下发。';
      });
      return;
    }

    setState(() => _busy = true);
    try {
      final result = await client.applyProcess(
        ProcessApplyRequest(
          pid: entry.pid!,
          startTicks: entry.startTicks!,
          cpuMask: clear ? null : _trimmed(_mask.text),
          priority: clear || _priority.isEmpty ? null : _priority,
          cpuSets: clear ? null : _trimmed(_cpuSets.text),
          clear: clear,
        ),
      );
      if (result.success == true) {
        _ok(
          '${clear ? '已清除' : '已下发'}：PID ${result.pid}'
          '${result.cpuMask == null ? '' : ' · 掩码 ${result.cpuMask}'}'
          '${result.priority == null ? '' : ' · ${result.priority}'}',
        );
      } else {
        setState(() {
          _noticeError = true;
          _notice = '下发失败：${result.error ?? '未知原因'}';
        });
      }
      await _reload();
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  String? _trimmed(String text) {
    final value = text.trim();
    return value.isEmpty ? null : value;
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

  List<ProcessEntryDto> get _visible {
    if (_filter.isEmpty) {
      return _processes;
    }
    final needle = _filter.toLowerCase();
    return _processes
        .where(
          (entry) =>
              (entry.name ?? '').toLowerCase().contains(needle) ||
              (entry.pid?.toString() ?? '').contains(needle),
        )
        .toList(growable: false);
  }

  @override
  Widget build(BuildContext context) {
    final state = AppStateScope.of(context);
    return Scaffold(
      title: '进程',
      isLoading: _busy,
      body: CustomScrollView(
        slivers: [
          SliverPadding(
            padding: const EdgeInsets.fromLTRB(20, 8, 20, 20),
            sliver: SliverList.list(
              children: [
                Row(
                  children: [
                    SizedBox(
                      width: 240,
                      child: TextField(
                        decoration: const InputDecoration(hintText: '按名字或 PID 过滤'),
                        onChanged: (value) => setState(() => _filter = value),
                      ),
                    ),
                    const SizedBox(width: 12),
                    OutlinedButton(
                      onPressed: state.isConnected && !_busy ? _reload : null,
                      child: const Text('刷新'),
                    ),
                  ],
                ),
                const SizedBox(height: 12),
                if (_notice != null)
                  NoticeBar(
                    message: _notice!,
                    isError: _noticeError,
                    onDismiss: () => setState(() => _notice = null),
                  ),
                if (!state.isConnected)
                  const EmptyHint(text: '未连接代理：进程枚举需要 Agent 在线。')
                else ...[
                  _selectedCard(),
                  const SizedBox(height: 16),
                  _listCard(),
                ],
              ],
            ),
          ),
        ],
      ),
    );
  }

  Widget _selectedCard() {
    final entry = _selected;
    return SectionCard(
      title: '单次下发',
      subtitle: entry == null
          ? '先在下面的列表里选一行'
          : 'PID ${entry.pid} · ${entry.name ?? '—'}',
      actions: [
        OutlinedButton(
          onPressed: entry == null || _busy ? null : () => _apply(clear: true),
          child: const Text('清除接管'),
        ),
        FilledButton(
          onPressed: entry == null || _busy ? null : _apply,
          child: const Text('下发'),
        ),
      ],
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          if (entry == null)
            const EmptyHint(text: '选中一行后可写 CPU 掩码、优先级与 CPU Sets。')
          else ...[
            KeyValueRow(label: '路径', value: entry.path ?? '未单查'),
            KeyValueRow(
              label: '当前亲和性',
              value: entry.affinity ?? '未单查',
            ),
            KeyValueRow(label: 'CPU Sets', value: entry.cpuSets ?? '未单查'),
            KeyValueRow(
              label: '优先级',
              value: entry.priority ?? '—',
            ),
            KeyValueRow(
              label: 'CPU 占用',
              value: entry.cpuPercent == null
                  ? '未单查'
                  : '${entry.cpuPercent!.toStringAsFixed(1)}%',
            ),
            const SizedBox(height: 12),
            Wrap(
              spacing: 12,
              runSpacing: 8,
              children: [
                Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      'CPU 掩码（十六进制）',
                      style: AppTextStyle.caption2.of(context).copyWith(
                        color: context.colorScheme.onSurfaceVariant,
                      ),
                    ),
                    const SizedBox(height: 4),
                    SizedBox(
                      width: 160,
                      child: TextField(
                        controller: _mask,
                        decoration: const InputDecoration(hintText: '如 0xFF'),
                      ),
                    ),
                  ],
                ),
                Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      'CPU Sets',
                      style: AppTextStyle.caption2.of(context).copyWith(
                        color: context.colorScheme.onSurfaceVariant,
                      ),
                    ),
                    const SizedBox(height: 4),
                    SizedBox(
                      width: 160,
                      child: TextField(
                        controller: _cpuSets,
                        decoration: const InputDecoration(hintText: '如 0-3'),
                      ),
                    ),
                  ],
                ),
                Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    Text(
                      '优先级',
                      style: AppTextStyle.caption2.of(context).copyWith(
                        color: context.colorScheme.onSurfaceVariant,
                      ),
                    ),
                    const SizedBox(height: 4),
                    SegmentedControl<String>(
                      segments: _priorities,
                      value: _priority,
                      onChanged: (value) => setState(() => _priority = value),
                    ),
                  ],
                ),
              ],
            ),
          ],
        ],
      ),
    );
  }

  Widget _listCard() {
    final rows = _visible;
    return SectionCard(
      title: '进程列表',
      subtitle: '${rows.length} / ${_processes.length} 行 · 路径与 CPU% 只对选中行单查',
      child: rows.isEmpty
          ? const EmptyHint(text: '没有进程。')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                _header(),
                for (final entry in rows.take(400))
                  _row(entry, entry.pid == _selected?.pid),
              ],
            ),
    );
  }

  Widget _header() {
    final style = AppTextStyle.caption2.of(
      context,
      emphasized: true,
    ).copyWith(color: context.colorScheme.onSurfaceVariant);
    return Padding(
      padding: const EdgeInsets.symmetric(vertical: 6),
      child: Row(
        children: [
          SizedBox(width: 80, child: Text('PID', style: style)),
          SizedBox(width: 220, child: Text('名称', style: style)),
          SizedBox(width: 110, child: Text('优先级', style: style)),
          SizedBox(width: 90, child: Text('CPU', style: style)),
          Expanded(child: Text('规则', style: style)),
        ],
      ),
    );
  }

  Widget _row(ProcessEntryDto entry, bool selected) {
    final colorScheme = context.colorScheme;
    final style = AppTextStyle.footnote.of(context);
    return GestureDetector(
      onTap: _busy ? null : () => _select(entry),
      behavior: HitTestBehavior.opaque,
      child: Container(
        padding: const EdgeInsets.symmetric(vertical: 6, horizontal: 4),
        decoration: BoxDecoration(
          color: selected
              ? colorScheme.primary.withValues(alpha: 0.12)
              : null,
          borderRadius: BorderRadius.circular(6),
        ),
        child: Row(
          children: [
            SizedBox(width: 80, child: Text('${entry.pid}', style: style)),
            SizedBox(
              width: 220,
              child: Text(
                entry.name ?? '—',
                maxLines: 1,
                overflow: TextOverflow.ellipsis,
                style: style,
              ),
            ),
            SizedBox(
              width: 110,
              child: Text(entry.priority ?? '—', style: style),
            ),
            SizedBox(
              width: 90,
              child: Text(
                entry.cpuPercent == null
                    ? '—'
                    : '${entry.cpuPercent!.toStringAsFixed(1)}%',
                style: style,
              ),
            ),
            Expanded(
              child: Text(
                entry.rule ?? '',
                maxLines: 1,
                overflow: TextOverflow.ellipsis,
                style: style.copyWith(color: colorScheme.onSurfaceVariant),
              ),
            ),
          ],
        ),
      ),
    );
  }
}
