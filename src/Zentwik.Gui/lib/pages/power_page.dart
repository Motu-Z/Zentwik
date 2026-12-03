import 'package:flutter/widgets.dart';
import 'package:prism_ui/prism_ui.dart';

import '../protocol/client.dart';
import '../protocol/errors.dart';
import '../protocol/models/models.dart';
import '../state/app_scope.dart';
import '../ui/scaffold/scaffold.dart';
import '../ui/widgets/common.dart';

/// 电源页：枚举 / 切换 / 改名 / 备份 / 删除 / 从备份恢复。
class PowerPage extends StatefulWidget {
  const PowerPage({super.key});

  @override
  State<PowerPage> createState() => _PowerPageState();
}

class _PowerPageState extends State<PowerPage> {
  bool _loaded = false;
  bool _busy = false;
  String? _notice;
  bool _noticeError = false;
  List<PowerSchemeDto> _schemes = const [];
  List<PowerSchemeBackupDto> _backups = const [];
  PowerSchemeDto? _selected;
  final TextEditingController _name = TextEditingController();
  final TextEditingController _template = TextEditingController();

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
    _template.dispose();
    super.dispose();
  }

  Future<void> _reload() async {
    final client = AppStateScope.of(context).client;
    if (client == null) {
      return;
    }
    setState(() => _busy = true);
    try {
      final schemes = await client.listPowerSchemes();
      final backups = await client.listPowerSchemeBackups();
      if (!mounted) {
        return;
      }
      setState(() {
        _schemes = schemes;
        _backups = backups;
        if (_selected != null) {
          _selected = schemes
              .where((scheme) => scheme.guid == _selected!.guid)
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

  void _select(PowerSchemeDto scheme) {
    setState(() {
      _selected = scheme;
      _name.text = scheme.name ?? '';
      _template.text = scheme.guid ?? '';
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
      title: '电源',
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
                  const EmptyHint(text: '未连接代理：电源方案操作需要 Agent 在线。')
                else ...[
                  _schemesCard(),
                  const SizedBox(height: 16),
                  _actionsCard(),
                  const SizedBox(height: 16),
                  _createCard(),
                  const SizedBox(height: 16),
                  _backupsCard(),
                ],
              ],
            ),
          ),
        ],
      ),
    );
  }

  Widget _schemesCard() {
    return SectionCard(
      title: '电源方案',
      subtitle: '${_schemes.length} 个 · 点击一行选中',
      actions: [
        OutlinedButton(
          onPressed: _busy ? null : _reload,
          child: const Text('刷新'),
        ),
      ],
      child: _schemes.isEmpty
          ? const EmptyHint(text: '没有枚举到方案。')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (final scheme in _schemes)
                  GestureDetector(
                    behavior: HitTestBehavior.opaque,
                    onTap: _busy ? null : () => _select(scheme),
                    child: Container(
                      padding: const EdgeInsets.symmetric(
                        vertical: 6,
                        horizontal: 4,
                      ),
                      decoration: BoxDecoration(
                        color: scheme.guid == _selected?.guid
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
                            child: scheme.active == true
                                ? Text(
                                    '●',
                                    style: TextStyle(
                                      color: context.colorScheme.primary,
                                    ),
                                  )
                                : null,
                          ),
                          SizedBox(
                            width: 280,
                            child: Text(
                              scheme.displayName,
                              style: AppTextStyle.footnote.of(context),
                            ),
                          ),
                          SizedBox(
                            width: 90,
                            child: Text(
                              scheme.builtIn == true ? '内置' : '自定义',
                              style: AppTextStyle.caption1.of(context).copyWith(
                                color: context.colorScheme.onSurfaceVariant,
                              ),
                            ),
                          ),
                          Expanded(
                            child: Text(
                              scheme.guid ?? '',
                              style: AppTextStyle.caption2.of(context).copyWith(
                                color: context.colorScheme.onSurfaceVariant,
                              ),
                            ),
                          ),
                          if (scheme.visible == false)
                            Text(
                              '需激活才可见',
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

  Widget _actionsCard() {
    final selected = _selected;
    return SectionCard(
      title: '对选中方案操作',
      subtitle: selected == null ? '先选中一行' : selected.displayName,
      actions: [
        OutlinedButton(
          onPressed: selected == null || _busy
              ? null
              : () => _run((client) async {
                  final scheme = await client.activatePowerScheme(
                    selected.guid!,
                  );
                  return '已切换到 ${scheme.displayName}';
                }),
          child: const Text('切换'),
        ),
        OutlinedButton(
          onPressed: selected == null || _busy
              ? null
              : () => _run((client) async {
                  final backup = await client.backupPowerScheme(
                    selected.guid!,
                  );
                  return '已备份：${backup.id}（${backup.settingCount ?? 0} 项设置）';
                }),
          child: const Text('备份'),
        ),
        OutlinedButton(
          onPressed: selected == null || _busy
              ? null
              : () => _run((client) async {
                  final result = await client.deletePowerScheme(
                    PowerSchemeDeleteRequest(guid: selected.guid!),
                  );
                  return result.deleted == true
                      ? '已删除，备份 ${result.backup?.id ?? '无'}'
                      : '服务端未删除';
                }),
          child: const Text('删除'),
        ),
        FilledButton(
          onPressed: selected == null || _busy
              ? null
              : () => _run((client) async {
                  final name = _name.text.trim();
                  if (name.isEmpty) {
                    return '名字为空，未改名。';
                  }
                  final scheme = await client.renamePowerScheme(
                    PowerSchemeNameRequest(guid: selected.guid!, name: name),
                  );
                  return '已改名为 ${scheme.displayName}';
                }),
          child: const Text('改名'),
        ),
      ],
      child: Row(
        children: [
          SizedBox(
            width: 280,
            child: TextField(
              controller: _name,
              decoration: const InputDecoration(hintText: '新名字'),
            ),
          ),
          const SizedBox(width: 12),
          Text(
            '删除默认留备份；备份可用下面的列表恢复。',
            style: AppTextStyle.caption2.of(
              context,
            ).copyWith(color: context.colorScheme.onSurfaceVariant),
          ),
        ],
      ),
    );
  }

  Widget _createCard() {
    return SectionCard(
      title: '从模板新建',
      subtitle: '模板可填内置 GUID 或现有方案 GUID；留空则用当前选中方案',
      actions: [
        FilledButton(
          onPressed: _busy
              ? null
              : () => _run((client) async {
                  final name = _name.text.trim();
                  final template = _template.text.trim().isNotEmpty
                      ? _template.text.trim()
                      : (_selected?.guid ?? '');
                  if (name.isEmpty || template.isEmpty) {
                    return '需要名字与模板 GUID。';
                  }
                  final scheme = await client.createPowerScheme(
                    PowerSchemeCreateRequest(template: template, name: name),
                  );
                  return '已创建 ${scheme.displayName}';
                }),
          child: const Text('新建'),
        ),
      ],
      child: Row(
        children: [
          SizedBox(
            width: 320,
            child: TextField(
              controller: _template,
              decoration: const InputDecoration(hintText: '模板 GUID'),
            ),
          ),
        ],
      ),
    );
  }

  Widget _backupsCard() {
    return SectionCard(
      title: '备份',
      subtitle: '${_backups.length} 份 · 恢复会新建一个方案，不覆盖原方案',
      child: _backups.isEmpty
          ? const EmptyHint(text: '还没有备份。')
          : Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                for (final backup in _backups)
                  Padding(
                    padding: const EdgeInsets.symmetric(vertical: 4),
                    child: Row(
                      children: [
                        SizedBox(
                          width: 240,
                          child: Text(
                            backup.displayName,
                            style: AppTextStyle.footnote.of(context),
                          ),
                        ),
                        SizedBox(
                          width: 90,
                          child: Text(
                            '${backup.settingCount ?? 0} 项',
                            style: AppTextStyle.caption1.of(context).copyWith(
                              color: context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        SizedBox(
                          width: 160,
                          child: Text(
                            backup.createdAt?.toLocal().toString() ?? '—',
                            style: AppTextStyle.caption1.of(context).copyWith(
                              color: context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        Expanded(
                          child: Text(
                            backup.id ?? '',
                            maxLines: 1,
                            overflow: TextOverflow.ellipsis,
                            style: AppTextStyle.caption2.of(context).copyWith(
                              color: context.colorScheme.onSurfaceVariant,
                            ),
                          ),
                        ),
                        TextButton(
                          onPressed: _busy || backup.id == null
                              ? null
                              : () => _run((client) async {
                                  final result = await client
                                      .restorePowerScheme(
                                        PowerSchemeRestoreRequest(
                                          backup: backup.id!,
                                        ),
                                      );
                                  return '已恢复 ${result.scheme?.displayName ?? ''}'
                                      '：写入 ${result.applied ?? 0} 项，失败 ${result.failed ?? 0} 项';
                                }),
                          child: const Text('恢复'),
                        ),
                      ],
                    ),
                  ),
              ],
            ),
    );
  }
}
