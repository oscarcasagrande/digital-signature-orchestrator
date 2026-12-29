using FluentAssertions;
using Orchestrator.Application.Processes;
using Orchestrator.Application.Workflow;
using Xunit;

namespace Orchestrator.UnitTests;

public class PollingTests
{
    [Theory]
    [InlineData(0, 0, 2)]
    [InlineData(1, 0, 3)]
    [InlineData(2, 0, 4.5)]
    [InlineData(13, 0, 300)]    // ceiling
    [InlineData(100000, 0, 300)]
    [InlineData(0, 900, 900)]   // the provider limit always wins
    [InlineData(100, 900, 900)]
    public void Interval_grows_to_the_ceiling_and_respects_the_provider(int polls, int floor, double expected) =>
        PollState.Delay(polls, new WorkflowOptions(), TimeSpan.FromSeconds(floor)).TotalSeconds.Should().BeApproximately(expected, 0.001);
}
