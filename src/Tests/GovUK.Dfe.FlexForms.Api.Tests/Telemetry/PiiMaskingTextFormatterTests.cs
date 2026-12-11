using Microsoft.Extensions.Configuration;
using GovUK.Dfe.FlexForms.Api.Telemetry;
using Serilog.Events;
using Serilog.Parsing;
using Xunit;

namespace GovUK.Dfe.FlexForms.Api.Tests.Telemetry;

public class PiiMaskingTextFormatterTests
{
    private const string FullEmail = "farshad.dashti@education.gov.uk";

    [Fact]
    public void Format_ShouldMaskEmailInMessage()
    {
        var output = Format($"Sent to {FullEmail} successfully");

        Assert.DoesNotContain(FullEmail, output);
        Assert.Contains("fa", output);
        Assert.Contains("ov.uk", output);
    }

    [Fact]
    public void Format_ShouldMaskEmailInException()
    {
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Error,
            new InvalidOperationException($"Failed for {FullEmail}"),
            new MessageTemplateParser().Parse("Request failed"),
            []);

        using var writer = new StringWriter();
        new PiiMaskingTextFormatter().Format(logEvent, writer);
        var output = writer.ToString();

        Assert.DoesNotContain(FullEmail, output);
        Assert.Contains("Request failed", output);
    }

    private static string Format(string message)
    {
        var logEvent = new LogEvent(
            DateTimeOffset.UtcNow,
            LogEventLevel.Information,
            null,
            new MessageTemplateParser().Parse(message),
            []);

        using var writer = new StringWriter();
        new PiiMaskingTextFormatter().Format(logEvent, writer);
        return writer.ToString();
    }

    [Fact]
    public void Create_WritesJsonOutsideDevelopment_AndTextInDevelopment_UnlessConfigured()
    {
        static string Render(string? format, string environmentName)
        {
            var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [PiiMaskingTextFormatter.FormatConfigurationKey] = format })
                .Build();
            var environment = new TestHostEnvironment { EnvironmentName = environmentName };
            var logEvent = new LogEvent(
                DateTimeOffset.UtcNow,
                LogEventLevel.Error,
                null,
                new MessageTemplateParser().Parse("Unhandled exception for {UserEmail}"),
                [
                    new LogEventProperty("UserEmail", new ScalarValue(FullEmail)),
                    new LogEventProperty("ErrorId", new ScalarValue("123456"))
                ]);
            using var writer = new StringWriter();
            PiiMaskingTextFormatter.Create(configuration, environment).Format(logEvent, writer);
            return writer.ToString();
        }

        var production = Render(null, "Production");
        Assert.StartsWith("{", production.TrimStart());
        Assert.Contains("\"ErrorId\":\"123456\"", production);
        Assert.DoesNotContain(FullEmail, production);
        Assert.StartsWith("[", Render(null, "Development"));
        Assert.StartsWith("{", Render("json", "Development").TrimStart());
        Assert.StartsWith("[", Render("text", "Production"));
    }

    private sealed class TestHostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
