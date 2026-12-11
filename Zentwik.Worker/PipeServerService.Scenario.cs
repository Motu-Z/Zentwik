using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Zentwik.Core.Capabilities;
using Zentwik.Core.Helpers;
using Zentwik.Core.Ipc;
using Zentwik.Core.Serialization;
using Zentwik.Core.Services;

namespace Zentwik.Worker
{
    /// <summary>命名管道服务端：请求-响应，一行一条 JSON，每次请求一个连接。</summary>
    internal sealed partial class PipeServerService : IWorkerService
    {
        /// <summary>全部场景规则的只读投影（不含总闸，理由见契约注释）。</summary>
        internal PipeResponse RunQueryScenarioRules()
        {
            List<ScenarioRulePayload> items = BuildScenarioRulePayloads(_scenarios.Rules);

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = $"共 {items.Count} 条场景规则",
                Payload = JsonSerializer.Serialize(items, IpcJsonContext.Default.ListScenarioRulePayload)
            };
        }

        /// <summary>ScenarioRule → 协议投影；派生值（TriggerText / ProfileName）不传。</summary>
        internal static List<ScenarioRulePayload> BuildScenarioRulePayloads(IReadOnlyList<ScenarioRule> rules)
        {
            List<ScenarioRulePayload> items = new(rules.Count);

            foreach (ScenarioRule rule in rules)
            {
                items.Add(new ScenarioRulePayload
                {
                    Id = rule.Id,
                    Trigger = rule.Trigger,
                    Argument = rule.Argument ?? string.Empty,
                    ProfileId = rule.ProfileId ?? string.Empty,
                    MaskId = rule.MaskId ?? string.Empty,
                    PowerSchemeId = rule.PowerSchemeId ?? string.Empty,
                    Priority = rule.Priority,
                    Enabled = rule.Enabled
                });
            }

            return items;
        }

        /// <summary>新增或覆盖一条场景规则；Id 为空 = 新建，传不存在的 Id 也按新建处理。</summary>
        internal async Task<PipeResponse> RunSaveScenarioRuleAsync(string? payload, CancellationToken token)
        {
            if (string.IsNullOrEmpty(payload))
                return Fail("缺少 Payload（需要 {id,trigger,argument,profileId,priority,enabled}）");

            ScenarioRulePayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.ScenarioRulePayload);
            }
            catch (JsonException ex)
            {
                return Fail($"保存场景规则失败：{ex.Message}");
            }

            if (request is null)
                return Fail("Payload 为空");

            string profileId = (request.ProfileId ?? string.Empty).Trim();
            string maskId = (request.MaskId ?? string.Empty).Trim();
            string powerSchemeId = (request.PowerSchemeId ?? string.Empty).Trim();

            // 三个动作全空 = 命中也没事可做。
            if (profileId.Length == 0 && maskId.Length == 0 && powerSchemeId.Length == 0)
                return Fail("至少要选一个动作：调校 / 调度 / 电源");

            if (profileId.Length > 0 && _plans.Find(PlanKind.Tuning, profileId) is null)
                return Fail($"方案不存在：{profileId}");

            if (maskId.Length > 0
                && _plans.Find(PlanKind.Scheduling, maskId) is null
                && _masks.FindById(maskId) is null)
                return Fail($"调度方案不存在：{maskId}");

            if (powerSchemeId.Length > 0
                && _plans.Find(PlanKind.Power, powerSchemeId) is null
                && !Guid.TryParse(powerSchemeId, out _))
                return Fail($"电源方案不存在：{powerSchemeId}");

            string argument = (request.Argument ?? string.Empty).Trim();

            // 进程类触发必须有进程名；电源类的 argument 必须为空，否则永不命中。
            bool isProcessTrigger = request.Trigger == ScenarioTrigger.ProcessRunning
                                 || request.Trigger == ScenarioTrigger.ProcessExited;

            if (isProcessTrigger && argument.Length == 0)
                return Fail($"trigger={request.Trigger} 时 argument 必须是进程名");

            if (!isProcessTrigger && argument.Length != 0)
                return Fail("电源类触发的 argument 必须为空");

            string id = (request.Id ?? string.Empty).Trim();
            bool created = id.Length == 0;

            (bool ok, string message) = await Task.Run(
                () =>
                {
                    ScenarioRule rule = new();

                    if (!created)
                    {
                        if (_scenarios.Rules.All(r => !string.Equals(r.Id, id, StringComparison.Ordinal)))
                            return (false, $"规则不存在：{id}");

                        rule.Id = id;
                    }

                    rule.Trigger = request.Trigger;
                    rule.Argument = argument;
                    rule.ProfileId = profileId;
                    rule.MaskId = maskId;
                    rule.PowerSchemeId = powerSchemeId;
                    rule.Priority = request.Priority;
                    rule.Enabled = request.Enabled;

                    if (!_scenarios.Save(rule))
                        return (false, "保存场景规则失败：写入磁盘失败");

                    return (true, created ? $"已新增场景规则（{rule.Id}）" : "已保存场景规则");
                },
                token).ConfigureAwait(false);

            if (!ok)
                return Fail(message);

            _log.Info($"场景规则已保存：{message}");

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = message,
                Payload = null
            };
        }

        /// <summary>删除一条场景规则。Payload 是规则 Id（不是触发参数）。</summary>
        internal async Task<PipeResponse> RunDeleteScenarioRuleAsync(string? payload, CancellationToken token)
        {
            string id = (payload ?? string.Empty).Trim();
            if (id.Length == 0)
                return Fail("Payload 必须是规则 Id");

            bool deleted = await Task.Run(() => _scenarios.Delete(id), token).ConfigureAwait(false);

            if (!deleted)
                return Fail($"规则不存在：{id}");

            _log.Info($"场景规则已删除：{id}");

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = "已删除场景规则",
                Payload = null
            };
        }

        /// <summary><c>query-scenario-state</c>：读总闸。</summary>
        internal PipeResponse RunQueryScenarioState() => ScenarioStateResponse($"自动切换{(_scenarios.Enabled ? "已开启" : "已关闭")}");

        /// <summary>set-scenario-enabled：拨总闸；必须走 SetEnabled 才会触发订阅 / 退订。</summary>
        internal PipeResponse RunSetScenarioEnabled(string? payload)
        {
            if (string.IsNullOrEmpty(payload))
                return Fail("缺少 Payload（需要 {\"enabled\":true}）");

            ScenarioStatePayload? request;
            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.ScenarioStatePayload);
            }
            catch (JsonException ex)
            {
                return Fail($"切换自动场景失败：{ex.Message}");
            }

            if (request is null)
                return Fail("Payload 不是合法的 set-scenario-enabled 请求");

            if (!_scenarios.SetEnabled(request.Enabled))
                return Fail("切换自动场景失败：写入磁盘失败");

            return ScenarioStateResponse(request.Enabled ? "自动切换已开启" : "自动切换已关闭");
        }

        private PipeResponse ScenarioStateResponse(string message) => new()
        {
            Version = WorkerPipeContract.ProtocolVersion,
            Success = true,
            Message = message,
            Payload = JsonSerializer.Serialize(
                new ScenarioStatePayload { Enabled = _scenarios.Enabled },
                IpcJsonContext.Default.ScenarioStatePayload)
        };
    }
}
