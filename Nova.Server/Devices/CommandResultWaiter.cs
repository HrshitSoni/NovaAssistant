using Nova.Core.Commands;
using System.Collections.Concurrent;

namespace Nova.Server.Devices;

public class CommandResultWaiter
{
    private readonly ConcurrentDictionary<
        string,
        TaskCompletionSource<NovaCommandResult>> _pending = new();

    public Task<NovaCommandResult> WaitAsync(
        string commandId,
        CancellationToken cancellationToken)
    {
        var source =
            new TaskCompletionSource<NovaCommandResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        _pending[commandId] = source;

        cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(commandId, out var pending))
            {
                pending.TrySetCanceled();
            }
        });

        return source.Task;
    }

    public bool Complete(NovaCommandResult result)
    {
        if (_pending.TryRemove(
                result.CommandId,
                out var source))
        {
            return source.TrySetResult(result);
        }

        return false;
    }
}