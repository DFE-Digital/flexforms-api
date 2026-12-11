using GovUK.Dfe.CoreLibs.Http.Logging;
using GovUK.Dfe.FlexForms.Api.Telemetry;
using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;
using Xunit;

namespace GovUK.Dfe.FlexForms.Api.Tests.Telemetry;

public class ErrorPreservingSamplingTelemetryProcessorTests
{
    private sealed class Recorder : ITelemetryProcessor
    {
        public List<ITelemetry> Items { get; } = [];
        public void Process(ITelemetry item) => Items.Add(item);
    }

    [Fact]
    public void FailuresAndItemsWithAnErrorId_SkipTheSampler()
    {
        var next = new Recorder();
        var sampler = new Recorder();
        var processor = new ErrorPreservingSamplingTelemetryProcessor(next, sampler);
        var trace = new TraceTelemetry("Unhandled exception");
        trace.Properties[LogContextKeys.ErrorId] = "123456";

        processor.Process(new RequestTelemetry { Success = false });
        processor.Process(new DependencyTelemetry { Success = false });
        processor.Process(trace);

        Assert.Equal(3, next.Items.Count);
        Assert.Empty(sampler.Items);
    }

    [Fact]
    public void OrdinaryItems_GoThroughTheSampler()
    {
        var next = new Recorder();
        var sampler = new Recorder();
        var processor = new ErrorPreservingSamplingTelemetryProcessor(next, sampler);

        processor.Process(new RequestTelemetry { Success = true });
        processor.Process(new TraceTelemetry("ordinary"));

        Assert.Empty(next.Items);
        Assert.Equal(2, sampler.Items.Count);
    }

    [Fact]
    public void ExceptionsAreExcludedFromSampling() =>
        Assert.Contains("Exception", ErrorPreservingSamplingTelemetryProcessor.ExcludedTypes);
}
