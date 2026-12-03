import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../format/units.dart';
import '../protocol/models/models.dart';
import '../state/app_scope.dart';
import '../state/app_state.dart';
import '../ui/scaffold/scaffold.dart';

/// 监控页：实时折线 + 逐核占用 + 逐核频率 + 代理概要。
class MonitorPage extends StatelessWidget {
  const MonitorPage({super.key});

  @override
  Widget build(BuildContext context) {
    final state = AppStateScope.of(context);
    final latest = state.latest;
    final history = state.history;

    return Scaffold(
      title: '监控',
      body: CustomScrollView(
        slivers: [
          SliverPadding(
            padding: const EdgeInsets.fromLTRB(20, 8, 20, 20),
            sliver: SliverList.list(
              children: [
                _MetricRow(state: state, latest: latest, history: history),
                const SizedBox(height: 16),
                _ProcessorCard(latest: latest),
                const SizedBox(height: 16),
                _ClockCard(latest: latest),
                const SizedBox(height: 16),
                _AgentCard(status: state.status),
              ],
            ),
          ),
        ],
      ),
    );
  }
}

class _MetricRow extends StatelessWidget {
  const _MetricRow({
    required this.state,
    required this.latest,
    required this.history,
  });

  final AppState state;
  final TelemetryDto? latest;
  final List<TelemetryDto> history;

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    final capacity = state.historyCapacity;
    final revision = latest?.timestamp?.millisecondsSinceEpoch ?? 0;

    double? pick(double? Function(TelemetryDto) selector) => selector(
      latest ?? const TelemetryDto(),
    );

    return Wrap(
      spacing: 12,
      runSpacing: 12,
      children: [
        _MetricCard(
          title: 'CPU 总占用',
          value: formatPercent(latest?.cpuTotalPercent),
          chart: LineChart(
            values: [
              for (final sample in history) sample.cpuTotalPercent ?? 0,
            ],
            revision: revision,
            capacity: capacity,
            minScale: 100,
            color: colorScheme.primary,
            baselineRatio: 1,
          ),
        ),
        _MetricCard(
          title: '封装功耗',
          value: formatWatts(latest?.packagePowerWatts),
          chart: LineChart(
            values: [
              for (final sample in history) sample.packagePowerWatts ?? 0,
            ],
            revision: revision,
            capacity: capacity,
            minScale: 120,
            color: colorScheme.tertiary,
            baselineRatio: 1,
          ),
        ),
        _MetricCard(
          title: '封装温度',
          value: formatCelsius(latest?.temperatureCelsius),
          chart: LineChart(
            values: [
              for (final sample in history) sample.temperatureCelsius ?? 0,
            ],
            revision: revision,
            capacity: capacity,
            minScale: 100,
            color: colorScheme.error,
            baselineRatio: 1,
          ),
        ),
        _MemoryCard(latest: latest),
        _MetricCard(
          title: '进程数',
          value: formatCount(latest?.processCount),
          note: pick((sample) => sample.processorCount?.toDouble()) == null
              ? null
              : '逻辑处理器 ${latest?.processorCount ?? '—'}',
        ),
      ],
    );
  }
}

class _MetricCard extends StatelessWidget {
  const _MetricCard({
    required this.title,
    required this.value,
    this.note,
    this.chart,
  });

  final String title;
  final String value;
  final String? note;
  final Widget? chart;

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    return SizedBox(
      width: 240,
      child: Card(
        child: Padding(
          padding: const EdgeInsets.all(14),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(
                title,
                style: AppTextStyle.footnote
                    .of(context)
                    .copyWith(color: colorScheme.onSurfaceVariant),
              ),
              const SizedBox(height: 6),
              Text(value, style: AppTextStyle.title2.of(context)),
              if (note != null) ...[
                const SizedBox(height: 2),
                Text(
                  note!,
                  style: AppTextStyle.caption2
                      .of(context)
                      .copyWith(color: colorScheme.onSurfaceVariant),
                ),
              ],
              if (chart != null) ...[
                const SizedBox(height: 10),
                SizedBox(height: 44, child: chart),
              ],
            ],
          ),
        ),
      ),
    );
  }
}

class _MemoryCard extends StatelessWidget {
  const _MemoryCard({required this.latest});

  final TelemetryDto? latest;

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    final total = latest?.memoryTotalBytes ?? 0;
    final available = latest?.memoryAvailableBytes ?? 0;
    final used = (total - available).clamp(0, total);
    final percent = total > 0 ? used * 100 / total : null;

    return SizedBox(
      width: 240,
      child: Card(
        child: Padding(
          padding: const EdgeInsets.all(14),
          child: Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(
                '内存',
                style: AppTextStyle.footnote
                    .of(context)
                    .copyWith(color: colorScheme.onSurfaceVariant),
              ),
              const SizedBox(height: 6),
              Text(
                total > 0 ? formatBytes(used) : kMissingValue,
                style: AppTextStyle.title2.of(context),
              ),
              const SizedBox(height: 2),
              Text(
                total > 0
                    ? '共 ${formatBytes(total)} · ${formatPercent(percent)}'
                    : '共 $kMissingValue',
                style: AppTextStyle.caption2
                    .of(context)
                    .copyWith(color: colorScheme.onSurfaceVariant),
              ),
              const SizedBox(height: 12),
              ProportionBar(
                segments: [
                  (value: used, color: colorScheme.primary),
                  (value: available.clamp(0, total), color: colorScheme.outline),
                ],
              ),
            ],
          ),
        ),
      ),
    );
  }
}

class _ProcessorCard extends StatelessWidget {
  const _ProcessorCard({required this.latest});

  final TelemetryDto? latest;

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    final utilization = latest?.processorUtilization;

    return Card(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text('逐逻辑处理器占用', style: AppTextStyle.headline.of(context)),
            const SizedBox(height: 12),
            if (utilization == null || utilization.isEmpty)
              Text(
                '未提供逐核占用（后端 includePerCore 关闭或尚未采样）',
                style: AppTextStyle.footnote
                    .of(context)
                    .copyWith(color: colorScheme.onSurfaceVariant),
              )
            else
              LayoutBuilder(
                builder: (context, constraints) {
                  final columns = (constraints.maxWidth / 120).floor().clamp(
                    2,
                    8,
                  );
                  return Wrap(
                    spacing: 8,
                    runSpacing: 8,
                    children: [
                      for (var index = 0; index < utilization.length; index++)
                        SizedBox(
                          width:
                              (constraints.maxWidth - (columns - 1) * 8) /
                              columns,
                          child: _CoreBar(
                            label: 'CPU $index',
                            percent: utilization[index],
                          ),
                        ),
                    ],
                  );
                },
              ),
          ],
        ),
      ),
    );
  }
}

class _CoreBar extends StatelessWidget {
  const _CoreBar({required this.label, required this.percent});

  final String label;
  final double percent;

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    final ratio = (percent / 100).clamp(0.0, 1.0);
    return Column(
      crossAxisAlignment: CrossAxisAlignment.start,
      children: [
        Row(
          mainAxisAlignment: MainAxisAlignment.spaceBetween,
          children: [
            Text(
              label,
              style: AppTextStyle.caption2
                  .of(context)
                  .copyWith(color: colorScheme.onSurfaceVariant),
            ),
            Text(label.isEmpty ? '' : formatPercent(percent), style: AppTextStyle.caption2.of(context)),
          ],
        ),
        const SizedBox(height: 3),
        ClipRRect(
          borderRadius: BorderRadius.circular(3),
          child: SizedBox(
            height: 5,
            child: Stack(
              children: [
                Positioned.fill(
                  child: ColoredBox(
                    color: SurfaceLevel.inset.colorOf(colorScheme),
                  ),
                ),
                FractionallySizedBox(
                  widthFactor: ratio,
                  child: ColoredBox(color: colorScheme.primary),
                ),
              ],
            ),
          ),
        ),
      ],
    );
  }
}

class _ClockCard extends StatelessWidget {
  const _ClockCard({required this.latest});

  final TelemetryDto? latest;

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    final clocks = latest?.coreClocks ?? const <CoreClockDto>[];

    return Card(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                Text('逐核频率', style: AppTextStyle.headline.of(context)),
                const SizedBox(width: 8),
                Text(
                  clocks.isEmpty ? '睡眠核不出现在列表里' : '${clocks.length} 个物理核',
                  style: AppTextStyle.caption1
                      .of(context)
                      .copyWith(color: colorScheme.onSurfaceVariant),
                ),
              ],
            ),
            const SizedBox(height: 12),
            if (clocks.isEmpty)
              Text(
                '未提供逐核频率（传感器间隔未到或平台不支持）',
                style: AppTextStyle.footnote
                    .of(context)
                    .copyWith(color: colorScheme.onSurfaceVariant),
              )
            else
              Wrap(
                spacing: 8,
                runSpacing: 8,
                children: [
                  for (final clock in clocks)
                    Container(
                      width: 104,
                      padding: const EdgeInsets.symmetric(
                        horizontal: 10,
                        vertical: 8,
                      ),
                      decoration: BoxDecoration(
                        color: SurfaceLevel.inset.colorOf(colorScheme),
                        borderRadius: BorderRadius.circular(10),
                      ),
                      child: Column(
                        crossAxisAlignment: CrossAxisAlignment.start,
                        children: [
                          Text(
                            'CCD${clock.ccd ?? '?'} · 核 ${clock.core ?? '?'}',
                            style: AppTextStyle.caption2
                                .of(context)
                                .copyWith(color: colorScheme.onSurfaceVariant),
                          ),
                          const SizedBox(height: 2),
                          Text(
                            formatGigahertz(clock.megahertz),
                            style: AppTextStyle.subheadline.of(
                              context,
                              emphasized: true,
                            ),
                          ),
                        ],
                      ),
                    ),
                ],
              ),
          ],
        ),
      ),
    );
  }
}

class _AgentCard extends StatelessWidget {
  const _AgentCard({required this.status});

  final AgentStatusDto? status;

  @override
  Widget build(BuildContext context) {
    final colorScheme = context.colorScheme;
    final rows = <(String, String)>[
      ('版本', status?.version ?? kMissingValue),
      ('协议', status == null ? kMissingValue : 'v${status!.protocolVersion}'),
      ('主机', status?.machineName ?? kMissingValue),
      ('运行方式', status == null
          ? kMissingValue
          : status!.runningAsService == true
          ? 'Windows 服务'
          : '控制台'),
      ('提权', status == null
          ? kMissingValue
          : (status!.elevated == true ? '是' : '否')),
      ('物理核 / 逻辑核', status == null
          ? kMissingValue
          : '${status!.physicalCoreCount} / ${status!.processorCount}'),
      ('运行时长', formatUptime(status?.uptimeSeconds)),
      ('数据目录', status?.dataDirectory ?? kMissingValue),
    ];

    return Card(
      child: Padding(
        padding: const EdgeInsets.all(16),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Text('代理概要', style: AppTextStyle.headline.of(context)),
            const SizedBox(height: 8),
            for (final row in rows)
              Padding(
                padding: const EdgeInsets.symmetric(vertical: 3),
                child: Row(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    SizedBox(
                      width: 140,
                      child: Text(
                        row.$1,
                        style: AppTextStyle.footnote
                            .of(context)
                            .copyWith(color: colorScheme.onSurfaceVariant),
                      ),
                    ),
                    Expanded(
                      child: SelectableText(
                        row.$2,
                        style: AppTextStyle.footnote.of(context),
                      ),
                    ),
                  ],
                ),
              ),
          ],
        ),
      ),
    );
  }
}
