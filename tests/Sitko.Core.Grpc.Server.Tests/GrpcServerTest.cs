using System.Globalization;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog.Core;
using Serilog.Events;
using Sitko.Core.App.Web;
using Sitko.Core.Xunit;
using Xunit;

namespace Sitko.Core.Grpc.Server.Tests;

public class GrpcServerTest : BaseTest
{
    public GrpcServerTest(ITestOutputHelper testOutputHelper) : base(testOutputHelper)
    {
    }

    [Fact]
    public async Task TestResponse()
    {
        var hostBuilder = WebApplication.CreateBuilder();
        _ = hostBuilder.AddSitkoCoreWeb().AddGrpcServer().RegisterService<GrpcTestService>();
        _ = hostBuilder.WebHost.UseTestServer();
        await using var host = hostBuilder.Build();
        _ = host.MapSitkoCore();
        await host.StartAsync(TestContext.Current.CancellationToken);
        var service = host.GetTestServer();
        var responseVersionHandler = new ResponseVersionHandler { InnerHandler = service.CreateHandler() };
        var client = new HttpClient(responseVersionHandler) { BaseAddress = new Uri("http://localhost") };
        using var channel = GrpcChannel.ForAddress(client.BaseAddress,
            new GrpcChannelOptions { HttpClient = client });
        var grpcClient = new TestService.TestServiceClient(channel);

        var response = await grpcClient.RequestAsync(new TestRequest(),
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(response.ResponseInfo.IsSuccess);
    }

    [Fact]
    public async Task StructuredLoggingMasksSensitiveProtobufFields()
    {
        const string token = "abcde-hidden-part-xyz";
        const string password = "password-in-test-fixture";
        const string shortToken = "short-token";
        const string wrappedToken = "abcde-wrapped-token-xyz";
        var request = new TestRequest
        {
            Diagnostics = new TestLogFields
            {
                Label = "visible-label",
                Token = token,
                Password = password,
                ShortToken = shortToken,
                WrappedToken = wrappedToken,
            },
        };

        var logEvent = await LogRequest(request);
        var fields = Assert.IsType<StructureValue>(logEvent.Properties["Request"]);
        var diagnostics = Assert.IsType<StructureValue>(
            Assert.Single(fields.Properties, static property => property.Name == "Diagnostics").Value);
        var values = diagnostics.Properties.ToDictionary(static property => property.Name, static property => property.Value);
        Assert.Equal("visible-label", Assert.IsType<ScalarValue>(values["Label"]).Value);
        Assert.Equal("abcde[REDACTED]xyz", Assert.IsType<ScalarValue>(values["Token"]).Value);
        Assert.Equal("[REDACTED]", Assert.IsType<ScalarValue>(values["Password"]).Value);
        Assert.Equal("[REDACTED]", Assert.IsType<ScalarValue>(values["ShortToken"]).Value);
        Assert.Equal("[REDACTED]", Assert.IsType<ScalarValue>(values["WrappedToken"]).Value);
        foreach (var secret in new[] { token, password, shortToken, wrappedToken })
        {
            Assert.DoesNotContain(secret, logEvent.RenderMessage(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            Assert.DoesNotContain(secret, fields.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task StructuredLoggingMasksProtobufCollectionsAndOpaqueFields()
    {
        const string listSecret = "list-only-password";
        const string mapSecret = "map-only-password";
        const string oneofSecret = "abcde-oneof-secret-xyz";
        const string opaqueSecret = "opaque-only-password";
        const string binarySecret = "binary-only-password";
        var request = new TestRequest
        {
            DiagnosticList = { new TestLogFields { Password = listSecret } },
            DiagnosticMap = { { "entry-key", new TestLogFields { Password = mapSecret } } },
            SelectedDiagnostic = new TestLogFields { FullyMaskedToken = oneofSecret },
            Opaque = Any.Pack(new TestLogFields { Label = opaqueSecret }),
            Binary = ByteString.CopyFromUtf8(binarySecret),
        };

        var logEvent = await LogRequest(request);

        var fields = Assert.IsType<StructureValue>(logEvent.Properties["Request"]);
        var values = fields.Properties.ToDictionary(static property => property.Name, static property => property.Value);
        var listItem = Assert.Single(Assert.IsType<SequenceValue>(values["DiagnosticList"]).Elements);
        AssertMaskedProperty(listItem, "Password");
        var mapEntry = Assert.Single(Assert.IsType<DictionaryValue>(values["DiagnosticMap"]).Elements);
        Assert.Equal("entry-key", mapEntry.Key.Value);
        AssertMaskedProperty(mapEntry.Value, "Password");
        AssertMaskedProperty(values["SelectedDiagnostic"], "FullyMaskedToken");
        Assert.DoesNotContain("UnselectedDiagnostic", values.Keys);
        Assert.Equal("[REDACTED]", Assert.IsType<ScalarValue>(values["Opaque"]).Value);
        Assert.Equal("[REDACTED]", Assert.IsType<ScalarValue>(values["Binary"]).Value);
        var rendered = logEvent.RenderMessage(CultureInfo.InvariantCulture);
        foreach (var secret in new[] { listSecret, mapSecret, oneofSecret, opaqueSecret, binarySecret })
        {
            Assert.DoesNotContain(secret, rendered, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task StructuredLoggingHidesEntireProtobufMessageWhenTraversalLimitIsExceeded()
    {
        var request = new TestRequest { Diagnostics = new TestLogFields { Label = "discarded-diagnostic" } };
        for (var index = 0; index < 1024; index++)
        {
            request.DiagnosticList.Add(new TestLogFields());
        }

        var logEvent = await LogRequest(request);

        Assert.Equal("[REDACTED]", Assert.IsType<ScalarValue>(logEvent.Properties["Request"]).Value);
        Assert.DoesNotContain("discarded-diagnostic", logEvent.RenderMessage(CultureInfo.InvariantCulture),
            StringComparison.Ordinal);
    }

    private static void AssertMaskedProperty(LogEventPropertyValue value, string name)
    {
        var properties = Assert.IsType<StructureValue>(value).Properties;
        var property = Assert.Single(properties, property => property.Name == name);
        Assert.Equal("[REDACTED]", Assert.IsType<ScalarValue>(property.Value).Value);
    }

    private static async Task<LogEvent> LogRequest(TestRequest request)
    {
        var sink = new RequestLogSink();
        var hostBuilder = WebApplication.CreateBuilder();
        var app = hostBuilder.AddSitkoCoreWeb();
        _ = app.AddGrpcServer();
        _ = app.ConfigureLogging((_, configuration) => configuration.WriteTo.Sink(sink));
        await using var host = hostBuilder.Build();
        var logger = host.Services.GetRequiredService<ILogger<GrpcServerTest>>();
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Protobuf diagnostic {@Request}", request);
        }

        return Assert.IsType<LogEvent>(sink.Event);
    }

    private sealed class RequestLogSink : ILogEventSink
    {
        public LogEvent? Event { get; private set; }

        public void Emit(LogEvent logEvent)
        {
            if (logEvent.MessageTemplate.Text == "Protobuf diagnostic {@Request}")
            {
                Event = logEvent;
            }
        }
    }

    private sealed class ResponseVersionHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            response.Version = request.Version;

            return response;
        }
    }
}
