using System.Threading;
using System.Threading.Tasks;

namespace MC2CheckerGui.Helpers;

/// <summary>スレッドプールをブロックしない非同期一時停止ゲート。</summary>
public sealed class AsyncPauseGate
{
    private volatile TaskCompletionSource _tcs = CreateCompleted();

    private static TaskCompletionSource CreateCompleted()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.TrySetResult();
        return tcs;
    }

    public void Pause()
    {
        if (_tcs.Task.IsCompleted)
            _tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Resume() => _tcs.TrySetResult();

    public Task WaitAsync(CancellationToken ct)
    {
        var task = _tcs.Task;
        return task.IsCompleted ? Task.CompletedTask : task.WaitAsync(ct);
    }
}

