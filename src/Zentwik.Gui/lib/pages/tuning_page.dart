import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../protocol/errors.dart';
import '../protocol/models/models.dart';
import '../state/app_scope.dart';
import '../state/app_state.dart';
import '../ui/scaffold/scaffold.dart';
import '../ui/widgets/common.dart';

/// 调校页：CO / 功耗墙 / Curve Shaper / Intel / 运行时 OC / 账本。
///
/// 所有写入都走管道，界面只回显服务端回读值；服务端说失败就显示失败原因，
/// 不在本地假装成功。
class TuningPage extends StatefulWidget {
  const TuningPage({super.key});

  @override
  State<TuningPage> createState() => _TuningPageState();
}

class _TuningPageState extends State<TuningPage> {
  static const _sections = <(int, String)>[
    (0, 'CO 偏移'),
    (1, '功耗墙'),
    (2, 'Curve Shaper'),
    (3, 'Intel'),
    (4, '运行时 OC'),
    (5, '账本'),
  ];

  int _section = 0;
  bool _loaded = false;
  bool _busy = false;
  String? _notice;
  bool _noticeError = false;

  TuningSnapshotDto? _tuning;
  PowerLimitStateDto? _powerLimit;
  CurveShaperDto? _curveShaper;
  IntelTuningSnapshotDto? _intel;
  OcProbeDto? _oc;
  FMaxRangeDto? _fmaxRange;
  List<LedgerEntry> _ledger = const [];

  final Map<int, TextEditingController> _coEditors = {};
  final TextEditingController _fmax = TextEditingController();
  final TextEditingController _fast = TextEditingController();
  final TextEditingController _slow = TextEditingController();
  final TextEditingController _tdc = TextEditingController();
  final TextEditingController _edc = TextEditingController();
  final TextEditingController _intelCore = TextEditingController();
  final TextEditingController _intelGt = TextEditingController();
  final TextEditingController _intelCache = TextEditingController();
  final TextEditingController _ocAllCore = TextEditingController();
  final TextEditingController _ocVoltage = TextEditingController();
  final TextEditingController _ocScalar = TextEditingController();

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
    for (final controller in _coEditors.values) {
      controller.dispose();
    }
    _fmax.dispose();
    _fast.dispose();
    _slow.dispose();
    _tdc.dispose();
    _edc.dispose();
    _intelCore.dispose();
    _intelGt.dispose();
    _intelCache.dispose();
    _ocAllCore.dispose();
    _ocVoltage.dispose();
    _ocScalar.dispose();
    super.dispose();
  }

  Future<void> _reload() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final tuning = await client.readTuning();
      final powerLimit = await client.readPowerLimit();
      final ledger = await client.listLedger();
      if (!mounted) {
        return;
      }
      setState(() {
        _tuning = tuning;
        _powerLimit = powerLimit;
        _ledger = ledger;
        _syncCoEditors(tuning);
        _fast.text = powerLimit.fastWatts?.toString() ?? '';
        _slow.text = powerLimit.slowWatts?.toString() ?? '';
        _tdc.text = powerLimit.baselineTdcAmps?.toString() ?? '';
        _edc.text = powerLimit.baselineEdcAmps?.toString() ?? '';
        _fmax.text = tuning.fmaxMhz?.toString() ?? '';
        _notice = null;
      });
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  void _syncCoEditors(TuningSnapshotDto tuning) {
    for (final core in tuning.cores) {
      final index = core.core;
      if (index == null) {
        continue;
      }
      final controller = _coEditors.putIfAbsent(
        index,
        () => TextEditingController(),
      );
      final text = core.offset?.toString() ?? '';
      if (controller.text != text) {
        controller.text = text;
      }
    }
  }

  void _fail(Object error) {
    if (!mounted) {
      return;
    }
    setState(() {
      _noticeError = true;
      _notice = _describe(error);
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

  String _describe(Object error) {
    if (error is ProtocolException) {
      final detail = error.detail;
      return detail == null || detail.isEmpty
          ? '${error.userMessage}（${error.code}）'
          : '${error.userMessage}：$detail（${error.code}）';
    }
    return error.toString();
  }

  Future<void> _writeCo() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    final cores = <CoreOffsetDto>[];
    for (final entry in _coEditors.entries) {
      final offset = parseIntOrNull(entry.value.text);
      if (offset == null) {
        continue;
      }
      final existing = _tuning?.cores
          .where((core) => core.core == entry.key)
          .firstOrNull;
      cores.add(
        CoreOffsetDto(core: entry.key, offset: offset, ccd: existing?.ccd),
      );
    }
    if (cores.isEmpty) {
      setState(() {
        _noticeError = true;
        _notice = '没有可写入的核：先填至少一个偏移值。';
      });
      return;
    }

    setState(() => _busy = true);
    try {
      final result = await client.writeCo(CoWriteRequest(cores: cores));
      final readback = result.cores.isEmpty
          ? '回读为空'
          : result.cores
                .map((core) => '核${core.core}=${core.offset}')
                .join(' ');
      if (result.success == true) {
        _ok('已写入并由 0xD5 回读：$readback');
      } else {
        setState(() {
          _noticeError = true;
          _notice = '写入未确认：${result.error ?? '回读与请求不一致'} · $readback';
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

  Future<void> _probeRange() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final range = await client.probeFMaxRange();
      if (!mounted) {
        return;
      }
      setState(() => _fmaxRange = range);
      if (range.supported == true) {
        _ok(
          '固件窗口 ${range.floorMhz}–${range.ceilingMhz} MHz，当前 ${range.currentMhz} MHz',
        );
      } else {
        setState(() {
          _noticeError = true;
          _notice = range.detail ?? '探测失败或平台不钳制 FMax。';
        });
      }
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Future<void> _writeFMax() async {
    final client = AppStateScope.of(context).client;
    final mhz = parseIntOrNull(_fmax.text);
    if (client == null || mhz == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final result = await client.writeFMax(FMaxWriteRequest(mhz: mhz));
      if (result.success == true) {
        _ok('FMax 已写入，0x6E 回读 ${result.actualMhz} MHz');
      } else {
        setState(() {
          _noticeError = true;
          _notice =
              'FMax 未生效：${result.error ?? '回读不符'}（回读 ${result.actualMhz ?? '—'} MHz）';
        });
      }
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Future<void> _applyPowerLimit() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final result = await client.applyPowerLimit(
        PowerLimitApplyRequest(
          fastWatts: parseIntOrNull(_fast.text),
          slowWatts: parseIntOrNull(_slow.text),
          tdcAmps: parseIntOrNull(_tdc.text),
          edcAmps: parseIntOrNull(_edc.text),
        ),
      );
      final items = result.items
          .map((item) => '${item.item}: ${item.state}')
          .join(' · ');
      if (result.rejectedReason != null) {
        setState(() {
          _noticeError = true;
          _notice = '被拒绝：${result.rejectedReason}';
        });
      } else {
        _ok('写入结果：$items${result.note == null ? '' : ' · ${result.note}'}');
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

  Future<void> _declareBaseline() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final state = await client.declarePowerLimitBaseline(
        PowerLimitBaselineRequest(
          tdcAmps: parseIntOrNull(_tdc.text),
          edcAmps: parseIntOrNull(_edc.text),
        ),
      );
      if (!mounted) {
        return;
      }
      setState(() => _powerLimit = state);
      _ok('基线已记录：TDC ${state.baselineTdcAmps ?? '未声明'} A，EDC ${state.baselineEdcAmps ?? '未声明'} A');
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Future<void> _probeCurveShaper() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final probe = await client.probeCurveShaper();
      if (!mounted) {
        return;
      }
      setState(() => _curveShaper = probe);
      if (probe.supported == true) {
        _ok('Curve Shaper 可用，读到 ${probe.values?.length ?? 0} 个点');
      } else {
        setState(() {
          _noticeError = true;
          _notice = probe.detail ?? '本平台不支持 Curve Shaper（0x84）。';
        });
      }
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Future<void> _loadIntel() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final intel = await client.readIntelTuning();
      if (!mounted) {
        return;
      }
      setState(() {
        _intel = intel;
        _intelCore.text = intel.voltageOffsetMillivolts?.toString() ?? '';
      });
      if (!intel.available) {
        setState(() {
          _noticeError = true;
          _notice = intel.detail ?? 'Intel 调校通道不可用。';
        });
      }
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Future<void> _writeIntel() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final result = await client.writeIntel(
        IntelWriteRequest(
          coreMillivolts: parseIntOrNull(_intelCore.text),
          graphicsMillivolts: parseIntOrNull(_intelGt.text),
          cacheMillivolts: parseIntOrNull(_intelCache.text),
        ),
      );
      if (result.success == true) {
        _ok('Intel 写入成功，回读 Core ${result.coreMillivolts ?? '—'} mV');
      } else {
        setState(() {
          _noticeError = true;
          _notice = 'Intel 写入失败：${result.error ?? '未知原因'}';
        });
      }
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Future<void> _probeOc() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final probe = await client.probeOc();
      if (!mounted) {
        return;
      }
      setState(() => _oc = probe);
      _ok(
        probe.supported == true
            ? '运行时 OC 可用，能力位 0x${(probe.rawCaps ?? 0).toRadixString(16)}'
            : (probe.detail ?? '不支持运行时 OC。'),
      );
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Future<void> _writeOc({bool? ocMode}) async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final result = await client.writeOc(
        OcWriteRequest(
          ocMode: ocMode,
          allCoreMhz: parseIntOrNull(_ocAllCore.text),
          cpuMillivolts: parseIntOrNull(_ocVoltage.text),
          pboScalar: parseIntOrNull(_ocScalar.text),
        ),
      );
      if (result.success == true) {
        _ok(
          'SMU 已接受命令：${result.accepted.join('、')}'
          '${result.failed.isEmpty ? '' : ' · 失败 ${result.failed.join('、')}'}',
        );
      } else {
        setState(() {
          _noticeError = true;
          _notice = 'OC 写入失败：${result.error ?? result.failed.join('、')}';
        });
      }
    } catch (error) {
      _fail(error);
    } finally {
      if (mounted) {
        setState(() => _busy = false);
      }
    }
  }

  Future<void> _release(String target) async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final released = await client.releaseLedger(target);
      _ok(released ? '已释放接管：$target' : '服务端未释放：$target');
      final ledger = await client.listLedger();
      if (mounted) {
        setState(() => _ledger = ledger);
      }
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
      title: '调校',
      isLoading: _busy,
      body: CustomScrollView(
        slivers: [
          SliverPadding(
            padding: const EdgeInsets.fromLTRB(20, 8, 20, 20),
            sliver: SliverList.list(
              children: [
                Row(
                  children: [
                    SegmentedControl<int>(
                      segments: _sections,
                      value: _section,
                      onChanged: (value) => setState(() => _section = value),
                    ),
                    const Spacer(),
                    TextButton(
                      onPressed: state.isConnected ? _reload : null,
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
                ..._sectionBody(state),
              ],
            ),
          ),
        ],
      ),
    );
  }

  List<Widget> _sectionBody(AppState state) {
    if (!state.isConnected) {
      return const [EmptyHint(text: '未连接代理：调校需要 Agent 在线。')];
    }
    return switch (_section) {
      0 => [_coSection(), const SizedBox(height: 16), _fmaxSection()],
      1 => [_powerLimitSection()],
      2 => [_curveShaperSection()],
      3 => [_intelSection()],
      4 => [_ocSection()],
      _ => [_ledgerSection()],
    };
  }

  Widget _coSection() {
    final tuning = _tuning;
    if (tuning == null) {
      return const SectionCard(title: 'CO 偏移', child: EmptyHint(text: '读取中…'));
    }
    if (!tuning.available) {
      return SectionCard(
        title: 'CO 偏移',
        child: EmptyHint(
          text: '调校通道不可用：${tuning.detail ?? tuning.availability ?? '未知原因'}',
        ),
      );
    }

    return SectionCard(
      title: 'Curve Optimizer 偏移',
      subtitle:
          '${tuning.vendor ?? '—'} · ${tuning.platform ?? '—'} · '
          '${tuning.simulated == true ? '模拟' : '真实'} · '
          '${tuning.persistsAcrossReboot == true ? '重启后保留' : '仅当前会话'}',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : () => _nudge(1),
          child: const Text('+1'),
        ),
        OutlinedButton(
          onPressed: _busy ? null : () => _nudge(-1),
          child: const Text('−1'),
        ),
        OutlinedButton(
          onPressed: _busy ? null : () => _nudge(null),
          child: const Text('归零'),
        ),
        FilledButton(
          onPressed: _busy ? null : _writeCo,
          child: const Text('写入'),
        ),
      ],
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          if (tuning.cores.isEmpty)
            const EmptyHint(text: '没有读到物理核：先确认 PawnIO 与 SMU 通道。')
          else
            Wrap(
              spacing: 8,
              runSpacing: 8,
              children: [
                for (final core in tuning.cores)
                  SizedBox(
                    width: 132,
                    child: Row(
                      children: [
                        SizedBox(
                          width: 44,
                          child: Text(
                            '核 ${core.core}',
                            style: AppTextStyle.caption1.of(context).copyWith(
                              color: context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        Expanded(
                          child: NumberField(
                            controller: _coEditors.putIfAbsent(
                              core.core ?? 0,
                              () => TextEditingController(),
                            ),
                            width: 76,
                            enabled: !_busy,
                          ),
                        ),
                      ],
                    ),
                  ),
              ],
            ),
          const SizedBox(height: 8),
          Text(
            '范围 −50…+30。写入后以 0xD5 回读值为准，界面不保留请求值。',
            style: AppTextStyle.caption2.of(
              context,
            ).copyWith(color: context.colorScheme.onSurfaceVariant),
          ),
        ],
      ),
    );
  }

  void _nudge(int? delta) {
    setState(() {
      for (final controller in _coEditors.values) {
        final current = parseIntOrNull(controller.text) ?? 0;
        final next = delta == null ? 0 : (current + delta).clamp(-50, 30);
        controller.text = next.toString();
      }
    });
  }

  Widget _fmaxSection() {
    final range = _fmaxRange;
    return SectionCard(
      title: 'FMax 频率上限',
      subtitle: range?.supported == true
          ? '固件窗口 ${range!.floorMhz}–${range.ceilingMhz} MHz · 当前 ${range.currentMhz} MHz'
          : '窗口未知：先探测，写越界值会被固件钳回',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : _probeRange,
          child: const Text('探测窗口'),
        ),
        FilledButton(
          onPressed: _busy ? null : _writeFMax,
          child: const Text('写入'),
        ),
      ],
      child: Row(
        children: [
          NumberField(controller: _fmax, hint: 'MHz', enabled: !_busy),
          const SizedBox(width: 8),
          Text(
            'MHz',
            style: AppTextStyle.footnote.of(context),
          ),
        ],
      ),
    );
  }

  Widget _powerLimitSection() {
    final limit = _powerLimit;
    if (limit == null) {
      return const SectionCard(title: '功耗墙', child: EmptyHint(text: '读取中…'));
    }
    return SectionCard(
      title: '功耗墙（PM 表当前值）',
      subtitle:
          '${limit.supported == true ? '支持' : '不支持'} · '
          '${limit.available == true ? '可读' : '不可读'}'
          '${limit.simulated == true ? ' · 模拟' : ''}'
          '${limit.error == null ? '' : ' · ${limit.error}'}',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : _declareBaseline,
          child: const Text('记基线'),
        ),
        FilledButton(
          onPressed: _busy ? null : _applyPowerLimit,
          child: const Text('写入'),
        ),
      ],
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          KeyValueRow(
            label: '当前 Fast / Slow',
            value: '${limit.fastWatts ?? '—'} W / ${limit.slowWatts ?? '—'} W',
          ),
          KeyValueRow(
            label: '熔断 Fast / Slow',
            value:
                '${limit.fusedFastWatts ?? '—'} W / ${limit.fusedSlowWatts ?? '—'} W',
          ),
          KeyValueRow(
            label: '熔断 TDC',
            value: '${limit.fusedTdcAmps ?? '—'} A',
          ),
          KeyValueRow(
            label: '已声明基线',
            value:
                'TDC ${limit.baselineTdcAmps ?? '未声明'} A · EDC ${limit.baselineEdcAmps ?? '未声明'} A',
          ),
          const SizedBox(height: 12),
          Wrap(
            spacing: 12,
            runSpacing: 8,
            children: [
              _labeledField('Fast (W)', _fast),
              _labeledField('Slow (W)', _slow),
              _labeledField('TDC (A)', _tdc),
              _labeledField('EDC (A)', _edc),
            ],
          ),
          const SizedBox(height: 8),
          Text(
            'TDC/EDC 没有回读通道：写入后只能确认「SMU 已接受命令」，数值无法确认。',
            style: AppTextStyle.caption2.of(
              context,
            ).copyWith(color: context.colorScheme.onSurfaceVariant),
          ),
        ],
      ),
    );
  }

  Widget _labeledField(String label, TextEditingController controller) {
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
        NumberField(controller: controller, width: 100, enabled: !_busy),
      ],
    );
  }

  Widget _curveShaperSection() {
    final probe = _curveShaper;
    final values = probe?.values;
    return SectionCard(
      title: 'Curve Shaper（0x84）',
      subtitle: probe == null
          ? '未探测'
          : probe.supported == true
          ? '可用 · ${values?.length ?? 0} 个点'
          : (probe.detail ?? '不支持'),
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : _probeCurveShaper,
          child: const Text('探测'),
        ),
      ],
      child: values == null || values.isEmpty
          ? const EmptyHint(text: '没有读到 15 个点：本平台可能无回读通道。')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (var band = 0; band < 5; band++)
                  Padding(
                    padding: const EdgeInsets.only(bottom: 6),
                    child: Row(
                      children: [
                        SizedBox(
                          width: 64,
                          child: Text(
                            '频段 $band',
                            style: AppTextStyle.caption1.of(context).copyWith(
                              color: context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        for (var level = 0; level < 3; level++)
                          Container(
                            margin: const EdgeInsets.only(right: 8),
                            padding: const EdgeInsets.symmetric(
                              horizontal: 10,
                              vertical: 4,
                            ),
                            decoration: BoxDecoration(
                              color: SurfaceLevel.inset.colorOf(
                                context.colorScheme,
                              ),
                              borderRadius: BorderRadius.circular(8),
                            ),
                            child: Text(
                              values.length > band * 3 + level
                                  ? values[band * 3 + level].toString()
                                  : '—',
                              style: AppTextStyle.footnote.of(context),
                            ),
                          ),
                      ],
                    ),
                  ),
                const SizedBox(height: 4),
                Text(
                  '只读探测：本阶段不做 Curve Shaper 写入。',
                  style: AppTextStyle.caption2.of(
                    context,
                  ).copyWith(color: context.colorScheme.onSurfaceVariant),
                ),
              ],
            ),
    );
  }

  Widget _intelSection() {
    final intel = _intel;
    return SectionCard(
      title: 'Intel 电压与睿频',
      subtitle: intel == null
          ? '未读取'
          : '${intel.availability ?? '—'} · ${intel.platform ?? '—'}',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : _loadIntel,
          child: const Text('读取'),
        ),
        FilledButton(
          onPressed: _busy ? null : _writeIntel,
          child: const Text('写入'),
        ),
      ],
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          if (intel != null && !intel.available)
            EmptyHint(text: intel.detail ?? '本机不是 Intel 平台。'),
          Wrap(
            spacing: 12,
            runSpacing: 8,
            children: [
              _labeledField('Core (mV)', _intelCore),
              _labeledField('GT (mV)', _intelGt),
              _labeledField('Cache (mV)', _intelCache),
            ],
          ),
        ],
      ),
    );
  }

  Widget _ocSection() {
    final probe = _oc;
    return SectionCard(
      title: 'AMD 运行时 OC（RSMU）',
      subtitle: probe == null
          ? '未探测'
          : probe.supported == true
          ? '可用 · 能力位 0x${(probe.rawCaps ?? 0).toRadixString(16)}'
          : (probe.detail ?? '不支持'),
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : _probeOc,
          child: const Text('探测'),
        ),
        OutlinedButton(
          onPressed: _busy ? null : () => _writeOc(ocMode: true),
          child: const Text('开启'),
        ),
        OutlinedButton(
          onPressed: _busy ? null : () => _writeOc(ocMode: false),
          child: const Text('关闭'),
        ),
        FilledButton(
          onPressed: _busy ? null : () => _writeOc(),
          child: const Text('写入'),
        ),
      ],
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          Wrap(
            spacing: 12,
            runSpacing: 8,
            children: [
              _labeledField('全核频率 (MHz)', _ocAllCore),
              _labeledField('CPU 电压 (mV)', _ocVoltage),
              _labeledField('PBO Scalar', _ocScalar),
            ],
          ),
          const SizedBox(height: 8),
          Text(
            '除 PBO Scalar 外都没有回读：成功只代表 SMU 接受了命令。',
            style: AppTextStyle.caption2.of(
              context,
            ).copyWith(color: context.colorScheme.onSurfaceVariant),
          ),
        ],
      ),
    );
  }

  Widget _ledgerSection() {
    return SectionCard(
      title: '状态账本',
      subtitle: '${_ledger.length} 条 · 释放后由方案或系统默认接管',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : _reload,
          child: const Text('刷新'),
        ),
      ],
      child: _ledger.isEmpty
          ? const EmptyHint(text: '账本为空：还没有任何写入被记录。')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (final entry in _ledger)
                  Padding(
                    padding: const EdgeInsets.symmetric(vertical: 4),
                    child: Row(
                      children: [
                        SizedBox(
                          width: 220,
                          child: Text(
                            entry.target ?? '—',
                            style: AppTextStyle.footnote.of(
                              context,
                              emphasized: true,
                            ),
                          ),
                        ),
                        SizedBox(
                          width: 90,
                          child: Text(
                            entry.ownerEnum?.name ?? '—',
                            style: AppTextStyle.caption1.of(context).copyWith(
                              color: context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        SizedBox(
                          width: 150,
                          child: Text(
                            '${entry.previousValue ?? '—'} → ${entry.actualValue ?? entry.desiredValue ?? '—'}',
                            style: AppTextStyle.caption1.of(context),
                          ),
                        ),
                        Expanded(
                          child: Text(
                            entry.statusEnum?.name ?? '—',
                            style: AppTextStyle.caption1.of(context).copyWith(
                              color: context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        TextButton(
                          onPressed: _busy || entry.target == null
                              ? null
                              : () => _release(entry.target!),
                          child: const Text('释放'),
                        ),
                      ],
                    ),
                  ),
              ],
            ),
    );
  }
}
