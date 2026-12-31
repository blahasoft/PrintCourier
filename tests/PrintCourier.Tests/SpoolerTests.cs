using PrintCourier.Windows;

namespace PrintCourier.Tests;

public class SpoolerTests
{
    [Theory]
    [InlineData(0, 0, StatusCodes.Ready)]
    [InlineData(0x400 | 0x100, 0x240, StatusCodes.Ready)] // printing, IO active
    [InlineData(0, 0x400, StatusCodes.Offline)]
    [InlineData(0x1, 0, StatusCodes.Paused)]
    [InlineData(0x10 | 0x80, 0, StatusCodes.Warning)]
    public void Status_of_a_printer(uint status, uint attributes, string expected) => Assert.Equal(expected, Spooler.Status(status, attributes).Code);

    [Theory]
    [InlineData(null, JobPhase.Done, false)]
    [InlineData(0x80u, JobPhase.Done, false)]
    [InlineData(0x1000u, JobPhase.Done, false)]
    [InlineData(0x100u, JobPhase.Canceled, false)]
    [InlineData(0x4u, JobPhase.Canceled, false)]
    [InlineData(0x0u, JobPhase.Waiting, false)]
    [InlineData(0x2010u, JobPhase.Printing, false)] // how Windows shows a job for a network printer that is off
    [InlineData(0x20u | 0x40u, JobPhase.Waiting, true)]
    [InlineData(0x2u, JobPhase.Waiting, true)]
    public void State_of_a_job(uint? status, JobPhase phase, bool problem)
    {
        var job = Spooler.Job(status);

        Assert.Equal((phase, problem), (job.Phase, job.Problem is not null));
    }

    [Fact]
    public void Job_that_the_agent_cancels_is_gone_only_after_it_leaves_the_queue()
    {
        Assert.Equal(JobPhase.Printing, Spooler.Job(0x4 | 0x10, canceling: true).Phase);
        Assert.Equal(JobPhase.Canceled, Spooler.Job(0x100 | 0x10, canceling: true).Phase);
        Assert.Equal(JobPhase.Done, Spooler.Job(null, canceling: true).Phase);
    }
}
