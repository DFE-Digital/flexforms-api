using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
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

/// <summary>
/// Builds the real Application Insights processor chain. Sampling must sit after the SDK's metric
/// extractor and Live Metrics processor, otherwise standard metrics and Live Metrics see sampled data.
/// </summary>
public class ErrorPreservingSamplingChainOrderTests
{
    private static List<string> BuildChain(bool? enableAdaptiveSampling = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ApplicationInsights:ConnectionString"] = "InstrumentationKey=00000000-0000-0000-0000-000000000000",
        };
        if (enableAdaptiveSampling is { } enabled)
            settings["ApplicationInsights:EnableAdaptiveSampling"] = enabled.ToString();

        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddApplicationInsightsTelemetry(builder.Configuration);
        builder.Services.AddApplicationInsightsTelemetryProcessor<ClientAbortedRequestTelemetryProcessor>();
        ErrorPreservingSamplingTelemetryProcessor.Register(builder.Services, builder.Configuration);

        using var app = builder.Build();
        var configuration = app.Services.GetRequiredService<TelemetryConfiguration>();
        return configuration.DefaultTelemetrySink.TelemetryProcessors.Select(p => p.GetType().Name).ToList();
    }

    [Fact]
    public void Sampling_RunsAfterMetricsAndLiveMetrics_JustBeforeTransmission()
    {
        var chain = BuildChain();

        Assert.Equal(
            ["ClientAbortedRequestTelemetryProcessor", "AutocollectedMetricsExtractor", "QuickPulseTelemetryProcessor",
             "ErrorPreservingSamplingTelemetryProcessor", "TransmissionProcessor"],
            chain);
    }

    [Fact]
    public void SdkAdaptiveSampling_IsReplaced_NotDoubled() =>
        Assert.DoesNotContain("AdaptiveSamplingTelemetryProcessor", BuildChain());

    [Fact]
    public void SamplingDisabledInConfiguration_NothingIsSampled()
    {
        var chain = BuildChain(enableAdaptiveSampling: false);

        Assert.DoesNotContain("ErrorPreservingSamplingTelemetryProcessor", chain);
        Assert.DoesNotContain("AdaptiveSamplingTelemetryProcessor", chain);
    }
}
