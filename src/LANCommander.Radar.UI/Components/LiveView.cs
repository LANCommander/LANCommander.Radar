using Microsoft.AspNetCore.Components;

namespace LANCommander.Radar.UI.Components;

/// <summary>
/// A view over in-memory state that changes on its own (heartbeats, syncs, polls): it reloads on a
/// timer. Views should only swap the collections they hand to tables when the data actually
/// changed, so a table keeps its page and sort between ticks.
/// </summary>
public abstract class LiveView : ComponentBase, IDisposable
{
    private Timer? _timer;
    private int _refreshing;

    protected virtual TimeSpan RefreshInterval => TimeSpan.FromSeconds(5);

    /// <summary>Whether the timer reloads the view. Views can expose this as a toggle.</summary>
    protected bool Live { get; set; } = true;

    /// <summary>Reads current state into the view's fields. Runs on the renderer's context.</summary>
    protected abstract void Load();

    protected override void OnInitialized()
    {
        Load();
        _timer = new Timer(_ => _ = TickAsync(), null, RefreshInterval, RefreshInterval);
    }

    protected void Reload()
    {
        Load();
        StateHasChanged();
    }

    private async Task TickAsync()
    {
        if (!Live || Interlocked.Exchange(ref _refreshing, 1) == 1)
            return;

        try
        {
            await InvokeAsync(Reload);
        }
        catch (ObjectDisposedException)
        {
            // The circuit went away between ticks.
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    public virtual void Dispose()
    {
        _timer?.Dispose();
        GC.SuppressFinalize(this);
    }
}
