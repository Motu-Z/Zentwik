using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Zentwik.Core.Serialization;

namespace Zentwik.Core.Helpers
{
    /// <summary>界面设置（主题 / 强调色 / 自启形态 / 关闭行为等），持久化到 %APPDATA%\Zentwik\ui.json。</summary>
    public sealed class UiSettings : INotifyPropertyChanged
    {
        /// <summary>出厂强调色。与 ThemeService 的默认色、通用页色板的兜底色同一值。</summary>
        public const string DefaultAccentHex = "#38BDF8";

        /// <summary>
        /// 属性变更通知。序列化时被忽略（事件不参与 JSON），AOT 源生成不受影响。
        /// </summary>
        public event PropertyChangedEventHandler? PropertyChanged;

        // 两个会广播变更的属性的后备字段。初值与属性默认值必须一致：
        // 枚举的 0 恰好是 None / Exit，但那是巧合，不写出来就等于靠枚举顺序成立。
        private AutoStartMode _autoStartMode = AutoStartMode.None;

        private CloseBehavior _closeBehavior = CloseBehavior.Exit;
        [JsonConverter(typeof(JsonStringEnumConverter<AppThemeMode>))]
        public AppThemeMode ThemeMode { get; set; } = AppThemeMode.System;

        /// <summary>强调色是否跟随 Windows 系统强调色。**默认 true**：首次安装、或配置文件里没有这个键时，一律跟随系统。</summary>
        public bool FollowSystemAccent { get; set; } = true;

        /// <summary>自定义强调色（十六进制，如 #38BDF8）。仅 FollowSystemAccent=false 时生效。</summary>
        public string CustomAccentHex { get; set; } = "#38BDF8";

        /// <summary>窗口材质：Mica / Acrylic / Solid。</summary>
        public string Backdrop { get; set; } = "Mica";

        /// <summary>窗口动效：Full / Reduced / Off。解析见 ThemeController.ParseMotion。</summary>
        public string Motion { get; set; } = "Full";

        // 启动与后台

        /// <summary>开机自启的形态（是否已注册计划任务 ZentwikAutoStart，以及拉起哪些进程）。</summary>
        [JsonConverter(typeof(JsonStringEnumConverter<AutoStartMode>))]
        public AutoStartMode AutoStartMode
        {
            get => _autoStartMode;
            set
            {
                // 只在真的变了的时候广播：App 的保存失败回滚路径会把同一个值再赋一遍，
                // 无脑广播会让托盘在那一次回滚里被销毁又重建。
                if (_autoStartMode == value)
                    return;

                _autoStartMode = value;
                OnPropertyChanged();
            }
        }

        /// <summary>点主窗口 X 时的行为。行为设置是用户设置，必须能选、能存。</summary>
        [JsonConverter(typeof(JsonStringEnumConverter<CloseBehavior>))]
        public CloseBehavior CloseBehavior
        {
            get => _closeBehavior;
            set
            {
                if (_closeBehavior == value)
                    return;

                _closeBehavior = value;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// 启动时自动应用调校：静默模式（-silent）下是否把 tuning.json 的 CO / FMax 写回 SMU。
        /// </summary>
        public bool ApplyTuningOnStartup { get; set; } = true;

        /// <summary>后台常驻调度：true 时按 schedules.json 的规则给新进程自动调度。</summary>
        public bool WatchProcessBinding { get; set; } = true;

        /// <summary>出错时用系统气泡提示（非阻塞）。默认 true：失败的写入 / 驱动异常必须让用户看见。</summary>
        public bool NotifyOnError { get; set; } = true;

        /// <summary>提示（Toast）停留秒数，1–30。界面读它决定气泡多久消失。</summary>
        public int ToastSeconds { get; set; } = 3;

        /// <summary>启动异常自动拦截：连续多次「写入调校后没走到完成」时，跳过下次开机自动调校。</summary>
        public bool SmartAntiBrick { get; set; } = true;

        /// <summary>智能休眠感知：从睡眠 / 休眠恢复后重新下发当前调校参数。</summary>
        public bool SmartHibernateAware { get; set; } = true;

        /// <summary>广播属性变更。只由本类的 setter 调用。</summary>
        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public class UiSettingsStore : IUiSettingsStore
    {
        private readonly IAppPaths _paths;

        public UiSettingsStore(IAppPaths paths)
        {
            ArgumentNullException.ThrowIfNull(paths);
            _paths = paths;
        }

        private string FilePath => _paths.File("ui.json");

        public UiSettings Settings { get; private set; } = new();

        public void Load()
        {
            try
            {
                Settings = ReadFromDisk() ?? new UiSettings();
            }
            catch
            {
                Settings = new UiSettings();
            }
        }

        /// <summary>读盘。**不做任何旧格式兼容**：本工程已裁定不背历史包袱， 旧键（AutoStart / showTrayIcon / backendService / accentVersion …） 读进来会被静默忽略，下次 Save 自然消失。</summary>
        private UiSettings? ReadFromDisk()
        {
            if (!File.Exists(FilePath))
                return null;

            string json = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize(json, AppJsonContext.Default.UiSettings) ?? new UiSettings();
        }

        /// <summary>恢复出厂：整份设置换回默认实例并落盘。</summary>
        public void ResetToFactory()
        {
            Settings = new UiSettings();
            Save();
        }

        public void Save()
        {
            // 写盘失败必须让调用方知道：吞掉会让 IPC 回 Success=true，
            // 界面显示已保存、重启后设置却回退。
            JsonFile.Write(FilePath, Settings, AppJsonContext.Default.UiSettings);
        }
    }
}
