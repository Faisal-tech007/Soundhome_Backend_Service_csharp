namespace SoundHome.Accounts;

/// <summary>Runs a job again and again. A failure is logged and tried again on the next round, waiting longer each time.</summary>
public sealed class Repeating(string name, TimeSpan every, Func<Task> job, ILogger log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var failures = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await job();
                failures = 0;
            }
            catch (Exception e)
            {
                failures++;
                log.LogWarning("{Job} failed {Failures} time(s): {Message}", name, failures, e.Message);
            }
            var wait = failures == 0 ? every : TimeSpan.FromSeconds(Math.Min(60, Math.Max(every.TotalSeconds, Math.Pow(2, failures))));
            await Task.Delay(wait, stop).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
