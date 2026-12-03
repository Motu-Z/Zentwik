using System.Text.Json;
using System.Text.Json.Nodes;
using Zentwik.Contracts.Json;
using Zentwik.Core.Diagnostics;
using Zentwik.Domain.Persistence;
using Zentwik.Domain.Processes;
using Zentwik.Domain.Settings;

namespace Zentwik.Core.State;

/// <summary>临时文件 + 原子替换；读取失败时保留原文件。</summary>
public sealed class StateStore
{
    private readonly string _path;
    private readonly string _tempPath;
    private readonly DiagnosticLog _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public StateStore(string dataDirectory, DiagnosticLog log)
    {
        Directory.CreateDirectory(dataDirectory);
        DataDirectory = dataDirectory;
        _path = Path.Combine(dataDirectory, "state.json");
        _tempPath = _path + ".tmp";
        _log = log;
    }

    public StateDocument Current { get; private set; } = new();

    /// <summary>载入结局的短标记，供启动汇总行使用（"新建"/"已加载"/"读取失败"）。</summary>
    public string LoadState { get; private set; } = "未知";

    public string DataDirectory { get; }

    public string FilePath => _path;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                // 不单独记一行：启动汇总行会带上「状态 新建」，单列一条只是刷屏。
                LoadState = "新建";
                Current = new StateDocument();
                return;
            }

            var json = await File.ReadAllTextAsync(_path, ct).ConfigureAwait(false);

            // 旧字段就地升级成当前结构后回写，别让同一份旧格式在磁盘上一躺就是几个版本。
            // 迁移是幂等的：改完这些字段就不存在了，下次加载不会重复写盘。
            var root = JsonNode.Parse(json);
            var migrated = root is JsonObject legacy && MigrateLegacyFields(legacy);

            var document = root?.Deserialize(ZentwikJson.Default.StateDocument);

            if (document is null)
            {
                throw new InvalidDataException("状态文件为空。");
            }

            if (document.SchemaVersion > StateDocument.CurrentSchemaVersion)
            {
                throw new InvalidDataException(
                    $"状态文件版本 {document.SchemaVersion} 高于当前支持 {StateDocument.CurrentSchemaVersion}，拒绝加载。");
            }

            // 旧文件可能缺少后加的集合字段，反序列化会得到 null；缺失按空集合处理，不当作损坏。
            // 数值设置项缺失会得到 0，须回落默认值，否则会被当成"间隔调成 0"。
            var ledger = document.Ledger ?? [];
            var legacyScheduling = ledger.Where(static entry => entry.Target.StartsWith("sched.", StringComparison.Ordinal)).ToArray();
            var keptLedger = legacyScheduling.Length == 0 ? ledger : ledger.Except(legacyScheduling).ToArray();

            Current = document with
            {
                Settings = UserSettingsRules.Normalize(document.Settings ?? new UserSettings()),
                Plans = document.Plans ?? [],
                Scenes = document.Scenes ?? [],
                Ledger = keptLedger,
                Masks = NormalizeMasks(document.Masks),
                EnabledOptionalModules = document.EnabledOptionalModules ?? [],
            };

            // 进程调度已改为内存态：旧文件里的 sched.* 条目没有跨重启意义，读入时丢掉并回写。
            migrated |= legacyScheduling.Length > 0;
            // 载入条目不单列一行：启动汇总行会报「状态 已加载（方案 x / 场景 y / 账本 z）」。
            LoadState = migrated ? "已升级" : "已加载";

            if (migrated)
            {
                try
                {
                    await WriteAtomicAsync(Current, ct).ConfigureAwait(false);
                    _log.Debug("状态文件已按当前结构重写：旧字段升级、冗余字段省略。");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 回写失败不影响本次运行：内存里已是新结构，下次启动再试。
                    _log.Warn($"状态文件结构升级后回写失败，下次启动重试：{ex.Message}");
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
        {
            LoadState = "读取失败";
            _log.Error($"读取状态失败，保留原文件：{ex.Message}");
            BackupCorruptFile();
            Current = new StateDocument();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>在锁内修改并落盘。修改函数返回 null 表示放弃写入。</summary>
    public async Task<StateDocument?> UpdateAsync(
        Func<StateDocument, StateDocument?> mutate,
        CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var next = mutate(Current);
            if (next is null)
            {
                return null;
            }

            await WriteAtomicAsync(next, ct).ConfigureAwait(false);
            Current = next;
            return next;
        }
        finally
        {
            _gate.Release();
        }
    }

    public Task<StateDocument?> UpdateSettingsAsync(UserSettings settings, CancellationToken ct = default) =>
        UpdateAsync(current => current with { Settings = settings }, ct);

    /// <summary>
    /// 丢弃解析不了的掩码条目并把掩码文本规范化：坏了一条不该让整份掩码库消失。
    /// 缺 Id 的旧条目补一个，否则删除与规则引用都无从下手。
    /// </summary>
    private static IReadOnlyList<CpuMask> NormalizeMasks(IReadOnlyList<CpuMask>? masks)
    {
        if (masks is not { Count: > 0 })
        {
            return [];
        }

        var normalized = new List<CpuMask>(masks.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);

        foreach (var mask in masks)
        {
            if (string.IsNullOrWhiteSpace(mask.Name) || !CpuMaskRules.TryParse(mask.Mask, out var bits) || bits == 0)
            {
                continue;
            }

            var id = string.IsNullOrWhiteSpace(mask.Id) ? Guid.NewGuid().ToString("N") : mask.Id;
            if (!ids.Add(id))
            {
                continue;
            }

            normalized.Add(mask with
            {
                Id = id,
                Name = mask.Name.Trim(),
                Mask = CpuMaskRules.Format(bits),
                Type = CpuMaskTypes.Parse(mask.Type),
            });
        }

        return normalized;
    }

    private async Task WriteAtomicAsync(StateDocument document, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, ZentwikJson.Default.StateDocument);

        // 落盘后再替换：断电时要么是旧文件，要么是新文件，不能留下半截内容。
        await using (var stream = new FileStream(_tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        File.Move(_tempPath, _path, overwrite: true);
    }

    /// <summary>
    /// 把旧结构的字段就地升级成当前结构，返回是否真的改过（决定要不要回写）：
    /// CO 偏移 <c>voltageOffsetMillivolts</c> 改名 <c>offset</c>；
    /// Intel 单值偏移 <c>intelVoltageOffsetMillivolts</c> 并入 <c>intel.coreMilliVolts</c>；
    /// 冗余字段 <c>kind</c>（与 planType 重复）与默认值 <c>auto:false</c> 删除。
    /// </summary>
    private static bool MigrateLegacyFields(JsonObject root)
    {
        if (root["plans"] is not JsonArray plans)
        {
            return false;
        }

        var changed = false;

        foreach (var plan in plans.OfType<JsonObject>())
        {
            // 类型由 planType 判别字段表达，kind 只是同信息的第二份。
            changed |= plan.Remove("kind");

            if (plan["cores"] is JsonArray cores)
            {
                foreach (var core in cores.OfType<JsonObject>())
                {
                    if (core["voltageOffsetMillivolts"] is { } legacyOffset)
                    {
                        // 已有新字段时以新字段为准，旧字段直接丢弃。
                        core["offset"] ??= legacyOffset.DeepClone();
                        core.Remove("voltageOffsetMillivolts");
                        changed = true;
                    }

                    if (core["auto"] is JsonValue auto
                        && auto.TryGetValue<bool>(out var explicitlyAuto)
                        && !explicitlyAuto)
                    {
                        core.Remove("auto");
                        changed = true;
                    }
                }
            }

            if (plan["intelVoltageOffsetMillivolts"] is not JsonValue legacyMillivolts)
            {
                continue;
            }

            var millivolts = legacyMillivolts.DeepClone();

            if (plan["intel"] is JsonObject intel)
            {
                intel["coreMilliVolts"] ??= millivolts;
            }
            else
            {
                plan["intel"] = new JsonObject { ["coreMilliVolts"] = millivolts };
            }

            plan.Remove("intelVoltageOffsetMillivolts");
            changed = true;
        }

        return changed;
    }

    /// <summary>状态文件损坏时留一份副本：后续保存会覆盖原文件，没有副本就无法人工恢复。</summary>
    private void BackupCorruptFile()
    {
        var backup = $"{_path}.corrupt";
        try
        {
            File.Copy(_path, backup, overwrite: true);
            _log.Warn($"原状态文件已备份为 {backup}。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warn($"备份损坏的状态文件失败：{ex.Message}");
        }
    }
}
