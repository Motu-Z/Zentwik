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
        /// <summary>解析 register-autostart 的 Payload；空 Payload 按旧语义处理，数值形态一律拒绝。</summary>
        internal static bool TryParseAutoStartMode(string? payload, out AutoStartMode mode)
        {
            if (string.IsNullOrWhiteSpace(payload))
            {
                mode = AutoStartMode.WorkerWithUI;
                return true;
            }

            string text = payload.Trim();

            if (int.TryParse(text, out _))
            {
                mode = AutoStartMode.None;
                return false;
            }

            if (Enum.TryParse(text, ignoreCase: true, out mode) && Enum.IsDefined(mode))
                return true;

            mode = AutoStartMode.None;
            return false;
        }

        /// <summary>注册 / 注销开机自启；失败一律 Success=false + Message，不抛异常。</summary>
        private async Task<PipeResponse> RunAutoStartAsync(AutoStartMode mode, CancellationToken token)
        {
            bool enable = mode != AutoStartMode.None;
            string action = enable ? "注册" : "注销";

            try
            {
                bool ok = await Task.Run(
                    () => enable ? _autoStart.Enable(mode) : _autoStart.Disable(),
                    token).ConfigureAwait(false);

                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = ok,
                    Message = ok
                        ? (enable
                            ? $"开机自启已{action}：{AutoStartService.DescribeMode(mode)}"
                            : $"开机自启已{action}")
                        : $"{action}开机自启失败，详见 Worker 日志",
                    Payload = null
                };
            }
            catch (Exception ex)
            {
                _log.Warn($"{action}开机自启异常：{ex.GetType().Name}: {ex.Message}");

                return new PipeResponse
                {
                    Version = WorkerPipeContract.ProtocolVersion,
                    Success = false,
                    Message = $"{action}开机自启异常：{ex.Message}",
                    Payload = null
                };
            }
        }

        /// <summary>统一失败响应；Version 必须写本端版本，否则对端判成版本不一致。</summary>

        internal PipeResponse RunQueryUiSettings() => UiSettingsResponse("ok");

        /// <summary>save-ui-settings：增量写 ui.json；「监听进程」翻转时同步启停监听。</summary>
        internal PipeResponse RunSaveUiSettings(string? payload)
        {
            if (string.IsNullOrEmpty(payload))
                return Fail("缺少 Payload");

            UiSettingsPayload? request;

            try
            {
                request = JsonSerializer.Deserialize(payload, IpcJsonContext.Default.UiSettingsPayload);
            }
            catch (JsonException ex)
            {
                return Fail($"保存界面设置失败：{ex.Message}");
            }

            if (request is null)
                return Fail("Payload 不是合法的 save-ui-settings 请求");

            UiSettings settings = _settings.Settings;

            if (request.AutoStartMode is { } autoStartText)
            {
                if (!Enum.TryParse(autoStartText, ignoreCase: true, out AutoStartMode mode)
                    || !Enum.IsDefined(mode)
                    || int.TryParse(autoStartText, out _))
                {
                    return Fail($"无法识别的自启形态：{autoStartText}");
                }

                settings.AutoStartMode = mode;
            }

            if (request.CloseBehavior is { } closeText)
            {
                if (!Enum.TryParse(closeText, ignoreCase: true, out CloseBehavior behavior)
                    || !Enum.IsDefined(behavior)
                    || int.TryParse(closeText, out _))
                {
                    return Fail($"无法识别的关闭行为：{closeText}");
                }

                settings.CloseBehavior = behavior;
            }

            if (request.ApplyTuningOnStartup is { } applyTuning)
                settings.ApplyTuningOnStartup = applyTuning;

            if (request.NotifyOnError is { } notifyOnError)
                settings.NotifyOnError = notifyOnError;

            if (request.ToastSeconds is { } toastSeconds)
                settings.ToastSeconds = Math.Clamp(toastSeconds, 1, 30);

            if (request.SmartAntiBrick is { } antiBrick)
                settings.SmartAntiBrick = antiBrick;

            bool hibernateChanged = false;

            if (request.SmartHibernateAware is { } hibernate && hibernate != settings.SmartHibernateAware)
            {
                settings.SmartHibernateAware = hibernate;
                hibernateChanged = true;
            }

            bool watchChanged = false;

            if (request.WatchProcessBinding is { } watch && watch != settings.WatchProcessBinding)
            {
                settings.WatchProcessBinding = watch;
                watchChanged = true;
            }

            try
            {
                _settings.Save();
            }
            catch (Exception ex)
            {
                return Fail($"设置已改但写盘失败：{ex.Message}");
            }

            // 关闭行为可能刚把托盘开关翻了个面，托盘宿主在主线程重评估一次。
            SettingsSaved?.Invoke();

            if (watchChanged)
            {
                if (settings.WatchProcessBinding)
                    _watcher.Start();
                else
                    _watcher.Stop();

                _log.Info($"进程调度监听已{(settings.WatchProcessBinding ? "启动" : "停止")}");
            }

            if (hibernateChanged)
            {
                if (settings.SmartHibernateAware)
                    _sleepWatcher.Start();
                else
                    _sleepWatcher.Stop();
            }

            return UiSettingsResponse("ok");
        }

        /// <summary><c>query-boot-guard</c>：读启动护栏状态（连续异常启动次数 / 是否已拦截）。</summary>
        private PipeResponse RunQueryBootGuard()
        {
            BootGuardStatus status = _bootGuard.Read();

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = "ok",
                Payload = JsonSerializer.Serialize(
                    new BootGuardStatusPayload
                    {
                        Failures = status.Failures,
                        Blocked = status.Blocked,
                        LastAttemptAt = status.LastAttemptAt,
                        BlockedAt = status.BlockedAt
                    },
                    IpcJsonContext.Default.BootGuardStatusPayload)
            };
        }

        private PipeResponse UiSettingsResponse(string message)
        {
            UiSettings s = _settings.Settings;

            return new PipeResponse
            {
                Version = WorkerPipeContract.ProtocolVersion,
                Success = true,
                Message = message,
                Payload = JsonSerializer.Serialize(
                    new UiSettingsPayload
                    {
                        AutoStartMode = s.AutoStartMode.ToString(),
                        CloseBehavior = s.CloseBehavior.ToString(),
                        ApplyTuningOnStartup = s.ApplyTuningOnStartup,
                        WatchProcessBinding = s.WatchProcessBinding,
                        NotifyOnError = s.NotifyOnError,
                        ToastSeconds = s.ToastSeconds,
                        SmartAntiBrick = s.SmartAntiBrick,
                        SmartHibernateAware = s.SmartHibernateAware
                    },
                    IpcJsonContext.Default.UiSettingsPayload)
            };
        }
    }
}
