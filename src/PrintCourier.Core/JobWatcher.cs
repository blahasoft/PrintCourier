namespace PrintCourier;

public enum JobPhase
{
    /// <summary>Waiting in the queue.</summary>
    Waiting,

    /// <summary>The system is sending it to the printer.</summary>
    Printing,

    /// <summary>The printer has it (it is printed or gone from the queue).</summary>
    Done,

    /// <summary>Somebody canceled it.</summary>
    Canceled,
}

/// <summary>What the queue says about a job right now.</summary>
/// <param name="Problem">A problem that stops it, as a text for people (offline, out of paper…).</param>
public readonly record struct JobSnapshot(JobPhase Phase, string? Problem = null);

public enum JobStep
{
    Wait,
    Done,

    /// <summary>The printer did not take the job over: cancel it and report.</summary>
    NotReady,
    Canceled,
}

/// <summary>
/// Watches a job in the queue until the printer takes it over. A problem that lasts for <see cref="ProblemTolerance"/> means the
/// printer is not ready, and so does a job that has not started within <see cref="TakeoverLimit"/>. A job that is still printing
/// by then (a big batch on a slow printer) counts as done - unless a network label printer refuses connections
/// (<see cref="Probed"/>): Windows shows a job for a printer that is off as "printing" for more than a minute.
/// </summary>
public sealed class JobWatcher
{
    public static readonly TimeSpan TakeoverLimit = TimeSpan.FromSeconds(20);

    public static readonly TimeSpan ProblemTolerance = TimeSpan.FromSeconds(4);

    /// <summary>A label reaches a network printer in less than a second; a job that is still queued after this is suspicious.</summary>
    public static readonly TimeSpan ProbeStart = TimeSpan.FromSeconds(3);

    public static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long to wait for a canceled job to really leave the queue (it takes 5 to 7 s on Windows).</summary>
    public static readonly TimeSpan RemovalLimit = TimeSpan.FromSeconds(15);

    private TimeSpan? problemSince, lastProbe;

    public string? Problem { get; private set; }

    /// <summary>Does the network printer accept connections? Null = not tried.</summary>
    public bool? Answers { get; private set; }

    public bool WantsProbe(TimeSpan elapsed) => elapsed >= ProbeStart && (lastProbe is not { } last || elapsed - last >= ProbeInterval);

    public void Probed(bool answers, TimeSpan elapsed) => (Answers, lastProbe) = (answers, elapsed);

    public JobStep Step(JobSnapshot job, TimeSpan elapsed)
    {
        Problem = job.Problem;
        if (job.Phase is JobPhase.Done or JobPhase.Canceled)
        {
            return job.Phase == JobPhase.Done ? JobStep.Done : JobStep.Canceled;
        }

        if (job.Problem is not null || Answers == false)
        {
            problemSince ??= elapsed;
            return elapsed - problemSince >= ProblemTolerance ? JobStep.NotReady : JobStep.Wait;
        }

        problemSince = null;
        if (elapsed < TakeoverLimit)
        {
            return JobStep.Wait;
        }

        return job.Phase == JobPhase.Printing ? JobStep.Done : JobStep.NotReady;
    }

    /// <summary>
    /// Waits until the printer takes the job over; otherwise removes the job and throws. A job that cannot be removed is an
    /// ordinary error, because it may still print later.
    /// </summary>
    /// <param name="address">Network address of a label printer that can be probed; null = do not probe.</param>
    /// <param name="read">Current state of the job.</param>
    /// <param name="cancelJob">Asks the queue to cancel the job; false = it refused.</param>
    public static async Task WatchAsync(string printer, PrinterStatus before, (string Host, int Port)? address,
        Func<CancellationToken, Task<JobSnapshot>> read, Func<CancellationToken, Task<bool>> cancelJob, CancellationToken cancel)
    {
        var watcher = new JobWatcher();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var job = await read(cancel);
            if (address is { } a && job.Phase is JobPhase.Waiting or JobPhase.Printing && watcher.WantsProbe(clock.Elapsed))
            {
                watcher.Probed(await Zebra.AnswersAsync(a.Host, a.Port, cancel), clock.Elapsed);
                job = await read(cancel);
            }

            switch (watcher.Step(job, clock.Elapsed))
            {
                case JobStep.Done:
                    return;
                case JobStep.Canceled:
                    throw PrintTexts.Canceled(printer);
                case JobStep.NotReady:
                    var reason = (watcher.Answers == false && address is { } t ? PrintTexts.NotAnswering(t.Host, t.Port).TrimEnd('.') : null)
                        ?? watcher.Problem
                        ?? (before.Code == StatusCodes.Warning ? before.Text?.TrimEnd('.') : null)
                        ?? Lang.T($"it did not start within {TakeoverLimit.TotalSeconds:0} s", $"do {TakeoverLimit.TotalSeconds:0} s nezačala tisknout");
                    throw await cancelJob(cancel) && await RemovedAsync(read, cancel)
                        ? PrintTexts.Removed(printer, reason)
                        : PrintTexts.Stuck(printer, reason);
                default:
                    await Task.Delay(300, cancel);
                    break;
            }
        }
    }

    private static async Task<bool> RemovedAsync(Func<CancellationToken, Task<JobSnapshot>> read, CancellationToken cancel)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while ((await read(cancel)).Phase is JobPhase.Waiting or JobPhase.Printing)
        {
            if (clock.Elapsed >= RemovalLimit)
            {
                return false;
            }

            await Task.Delay(250, cancel);
        }

        return true;
    }
}
