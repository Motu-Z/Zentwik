import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../format/units.dart';
import '../protocol/models/models.dart';
import '../state/app_scope.dart';
import '../ui/scaffold/scaffold.dart';
import '../ui/widgets/common.dart';

/// 日志页：诊断概要 + 最近日志。
class LogPage extends StatefulWidget {
  const LogPage({super.key});

  @override
  State<LogPage> createState() => _LogPageState();
}

class _LogPageState extends State<LogPage> {
  bool _loaded = false;
  bool _busy = false;
  String? _error;
  DoctorDto? _doctor;
  List<LogEntryDto> _entries = const [];
  String _level = '';

  static const _levels = <(String, String)>[
    ('', '全部'),
    ('error', 'Error'),
    ('warning', 'Warning'),
    ('info', 'Info'),
  ];

  @override
  void didChangeDependencies() {
    super.didChangeDependencies();
    final state = AppStateScope.of(context);
    if (!_loaded && state.isConnected) {
      _loaded = true;
      _reload();
    }
  }

  Future<void> _reload() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final doctor = await client.doctor();
      final entries = await client.logs(limit: 400);
      if (!mounted) {
        return;
      }
      setState(() {
        _doctor = doctor;
        _entries = entries;
        _error = null;
      });
    } catch (error) {
      if (!mounted) {
        return;
      }
      setState(() => _error = error.toString());
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  List<LogEntryDto> get _visible {
    if (_level.isEmpty) {
      return _entries;
    }
    return _entries
        .where((entry) => (entry.level ?? '').toLowerCase() == _level)
        .toList(growable: false);
  }

  @override
  Widget build(BuildContext context) {
    final state = AppStateScope.of(context);
    final doctor = _doctor;
    return Scaffold(
      title: '日志',
      isLoading: _busy,
      body: CustomScrollView(
        slivers: [
          SliverPadding(
            padding: const EdgeInsets.fromLTRB(20, 8, 20, 20),
            sliver: SliverList.list(
              children: [
                Row(
                  children: [
                    SegmentedControl<String>(
                      segments: _levels,
                      value: _level,
                      onChanged: (value) => setState(() => _level = value),
                    ),
                    const Spacer(),
                    OutlinedButton(
                      onPressed: state.isConnected && !_busy ? _reload : null,
                      child: const Text('刷新'),
                    ),
                  ],
                ),
                const SizedBox(height: 12),
                if (_error != null) NoticeBar(message: _error!, isError: true),
                if (!state.isConnected)
                  const EmptyHint(text: '未连接代理：日志需要 Agent 在线。')
                else ...[
                  if (doctor != null) _doctorCard(doctor),
                  const SizedBox(height: 16),
                  _logCard(),
                ],
              ],
            ),
          ),
        ],
      ),
    );
  }

  Widget _doctorCard(DoctorDto doctor) {
    return SectionCard(
      title: '诊断',
      subtitle:
          '${doctor.version ?? '—'} · 协议 v${doctor.protocolVersion ?? '—'} · '
          '${doctor.simulated == true ? '模拟' : '真实'} · '
          '运行 ${formatUptime(doctor.uptimeSeconds)}',
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          KeyValueRow(label: '数据目录', value: doctor.dataDirectory ?? '—'),
          KeyValueRow(label: '状态文件', value: doctor.statePath ?? '—'),
          KeyValueRow(label: '日志目录', value: doctor.logDirectory ?? '—'),
          KeyValueRow(
            label: '方案 / 场景 / 账本',
            value:
                '${doctor.planCount ?? 0} / ${doctor.sceneCount ?? 0} / ${doctor.ledgerEntryCount ?? 0}',
          ),
          KeyValueRow(
            label: '提权 / 服务',
            value:
                '${doctor.elevated == true ? '已提权' : '未提权'} · '
                '${doctor.runningAsService == true ? '服务模式' : '控制台模式'}',
          ),
          KeyValueRow(
            label: '能力',
            value: doctor.capabilities.isEmpty
                ? '—'
                : doctor.capabilities
                      .map((cap) => '${cap.id}=${cap.state}')
                      .join(' · '),
          ),
          if (doctor.recentErrors.isNotEmpty) ...[
            const SizedBox(height: 8),
            Text(
              '最近错误',
              style: AppTextStyle.footnote.of(context, emphasized: true),
            ),
            for (final entry in doctor.recentErrors.take(5))
              Padding(
                padding: const EdgeInsets.only(top: 4),
                child: Text(
                  '${entry.displayLevel} · ${entry.message ?? ''}',
                  style: AppTextStyle.caption1.of(
                    context,
                  ).copyWith(color: context.colorScheme.error),
                ),
              ),
          ],
        ],
      ),
    );
  }

  Widget _logCard() {
    final rows = _visible;
    return SectionCard(
      title: '日志',
      subtitle: '${rows.length} 条（上限 400）',
      child: rows.isEmpty
          ? const EmptyHint(text: '没有日志。')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (final entry in rows)
                  Padding(
                    padding: const EdgeInsets.symmetric(vertical: 3),
                    child: Row(
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        SizedBox(
                          width: 150,
                          child: Text(
                            entry.timestamp?.toLocal().toString() ?? '—',
                            style: AppTextStyle.caption2.of(context).copyWith(
                              color: context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        SizedBox(
                          width: 80,
                          child: Text(
                            entry.displayLevel,
                            style: AppTextStyle.caption2.of(context).copyWith(
                              color: (entry.level ?? '').toLowerCase() == 'error'
                                  ? context.colorScheme.error
                                  : context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        Expanded(
                          child: SelectableText(
                            entry.message ?? '',
                            style: AppTextStyle.caption1.of(context),
                          ),
                        ),
                      ],
                    ),
                  ),
              ],
            ),
    );
  }
}
