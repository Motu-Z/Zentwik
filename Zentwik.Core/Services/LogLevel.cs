namespace Zentwik.Core.Services
{
    public enum LogLevel
    {
        /// <summary>详细运行信息，只在诊断版或显式开启时才落盘。</summary>
        Debug,

        Info,

        Warn,

        Error,

        /// <summary>致命错误：进程已无法继续正常工作；与 Error 的区别是要不要用户动手。</summary>
        Critical
    }
}
