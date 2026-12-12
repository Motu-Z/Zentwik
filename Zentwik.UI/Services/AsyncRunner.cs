namespace Zentwik.UI.Services;

/// <summary>异步命令的唯一收口：异常一律按失败上报</summary>
public static class AsyncRunner
{
    /// <summary>发起一个异步动作，不等待结果。</summary>
    public static void Fire(Func<Task> action) => _ = Run(action);

    /// <summary>执行异步动作。</summary>
    public static Task Run(Func<Task> action) => Run(action, ViewModels.ToastService.Instance.ShowFailure);

    private static async Task Run(Func<Task> action, Action<string, string> report)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            report(ex.Message, "命令执行失败");
        }
    }
}
