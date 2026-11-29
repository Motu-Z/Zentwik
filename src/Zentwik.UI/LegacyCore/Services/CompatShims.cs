namespace Zentwik.Core.Services
{
    public static class SmuReader
    {
        public const int CoMin = -50;
        public const int CoMax = 30;
        public const uint FMaxMin = 1000;
        public const uint FMaxMax = 7000;
    }

    public static class ProcessWatcher
    {
        public const string ParkingSuffix = "（受核心停泊限制）";
    }
}

namespace Zentwik.Core.Helpers
{
    public static class AutoStartService
    {
        public static bool IsRegistered() => false;
    }
}
