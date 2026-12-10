namespace ThreeCommerce.Admin.Services;

/// <summary>
/// The circuit's step-up MFA prompt (ADR-0085). Scoped = one per Blazor circuit. <see cref="GatewayClient"/> asks it for an
/// authenticator code when a sensitive admin call comes back <c>403 step_up_required</c>; the <c>StepUpDialog</c>
/// component on the page renders it and answers with the code (or null when the operator cancels). Without a mounted
/// dialog (<see cref="HasHost"/> false) nobody is asked and the 403 goes back to the page, which shows its message.
/// </summary>
public sealed class StepUpPrompt
{
    private TaskCompletionSource<string?>? _pending;
    private int _hosts;

    /// <summary>Raised whenever the dialog should re-render (opened, closed, new error).</summary>
    public event Func<Task>? Changed;

    public bool IsOpen { get; private set; }

    /// <summary>Why the previous code didn't do (wrong code, too many attempts …) — a resource key, or null.</summary>
    public string? ErrorKey { get; private set; }

    public bool HasHost => _hosts > 0;

    /// <summary>A code was submitted and is being verified (the dialog disables its buttons).</summary>
    public bool IsVerifying { get; private set; }

    public void Attach() => _hosts++;

    public void Detach()
    {
        _hosts = Math.Max(0, _hosts - 1);
        if (_hosts == 0)
        {
            // The page went away mid-prompt: the waiting call gives up (returns its 403).
            _pending?.TrySetResult(null);
        }
    }

    /// <summary>Opens the dialog and waits for the operator's code; null = cancelled (or no dialog on this page).</summary>
    public async Task<string?> RequestCodeAsync(string? errorKey)
    {
        if (!HasHost)
        {
            return null;
        }

        _pending?.TrySetResult(null);
        var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = pending;
        IsOpen = true;
        IsVerifying = false;
        ErrorKey = errorKey;
        await NotifyAsync();
        return await pending.Task;
    }

    /// <summary>The dialog's answer.</summary>
    public Task SubmitAsync(string code) => Answer(string.IsNullOrWhiteSpace(code) ? null : code.Trim());

    public Task CancelAsync() => Answer(null);

    /// <summary>The call finished (verified and retried, or gave up): close the dialog.</summary>
    public Task CloseAsync()
    {
        if (!IsOpen)
        {
            return Task.CompletedTask;
        }

        IsOpen = false;
        IsVerifying = false;
        ErrorKey = null;
        return NotifyAsync();
    }

    private Task Answer(string? code)
    {
        var pending = _pending;
        _pending = null;
        IsVerifying = code is not null;
        ErrorKey = null;
        if (code is null)
        {
            IsOpen = false;
        }

        pending?.TrySetResult(code);
        return NotifyAsync();
    }

    private async Task NotifyAsync()
    {
        if (Changed is { } changed)
        {
            foreach (var handler in changed.GetInvocationList().Cast<Func<Task>>())
            {
                await handler();
            }
        }
    }
}
