using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NServiceBus.Features;
using NServiceBus.Installation;
using NServiceBus.MessageMutator;
using NServiceBus.Pipeline;

using NServiceBus.Configuration.AdvancedExtensibility;

var configuration = new EndpointConfiguration("TrimmedEndpoint");
string? startupDiagnostics = null;
configuration.CustomDiagnosticsWriter((diagnostics, _) =>
{
    startupDiagnostics = diagnostics;
    return Task.CompletedTask;
});
configuration.AssemblyScanner().Disable = true;
configuration.UseSerialization<SystemJsonSerializer>().Options(new JsonSerializerOptions
{
    TypeInfoResolver = TrimmedEndpointJsonContext.Default
});
var storageDirectory = Path.Combine(Path.GetTempPath(), "nservicebus-learning-trimmed");
configuration.UseTransport<LearningTransport>().StorageDirectory(storageDirectory);
configuration.UsePersistence<LearningPersistence>();
// The learning saga persister serializes saga data with System.Text.Json; provide source-generated metadata for AOT.
configuration.GetSettings().Set("LearningSagaPersistence.SerializerOptions", new JsonSerializerOptions
{
    TypeInfoResolver = SagaDataJsonContext.Default
});

// Only send-only message types need explicit registration: types handled by AddHandler/AddSaga are
// registered by the generated code, and duplicating them here would mask failures in that automatic path.
// Duplicate registration must be harmless (first registration wins).
configuration.AddMessageType<OutgoingCommand>();
configuration.AddMessageType<OutgoingCommand>();
configuration.AddMessageType<UnobtrusiveCommand>();
configuration.Conventions().DefiningCommandsAs(type =>
    type == typeof(UnobtrusiveCommand) ||
    (type != typeof(ICommand) && typeof(ICommand).IsAssignableFrom(type)));
// A queue per run keeps reports from earlier or concurrent runs out of the verification.
var monitoringQueue = $"particular.monitoring-{Guid.NewGuid():N}";
const string metricsInstanceId = "trimmed-instance";
var metricsTimeToBeReceived = TimeSpan.FromMinutes(5);
var metrics = configuration.EnableMetrics();
metrics.SendMetricDataToServiceControl(monitoringQueue, TimeSpan.FromSeconds(1), metricsInstanceId);
metrics.SetServiceControlMetricsMessageTTBR(metricsTimeToBeReceived);
configuration.EnableFeature<TrimmedScenarioFeature>();
configuration.EnableInstallers();
configuration.AddHandler<MyHandler>();
configuration.AddHandler<FailsOnceHandler>();
// Exercise the typed replacement APIs so their trimming-sensitive, annotated paths are covered.
configuration.RegisterMessageMutator(new ReplacesIncomingMessageInstance());
configuration.RegisterMessageMutator(new ReplacesOutgoingMessage());
configuration.AddSaga<OrderSaga>();

var endpoint = await Endpoint.Start(configuration);
IMessageSession session = endpoint;

// Generated handler path.
await session.SendLocal<MyCommand>(new MyCommand { SomeValue = "hello" });
await WaitFor(() => MyHandler.Invoked);

// The immediate retry raises the Retries signal that the component reports.
await session.SendLocal<FailsOnceCommand>(new FailsOnceCommand());
await WaitFor(() => FailsOnceHandler.Succeeded);

// Saga start + timeout path.
await session.SendLocal<StartOrderCommand>(new StartOrderCommand { OrderId = "order-1" });
await WaitFor(() => OrderSaga.Started && OrderSaga.TimedOut);

// Saga handle path (correlated via OrderId).
await session.SendLocal<HandleOrderCommand>(new HandleOrderCommand { OrderId = "order-1" });
await WaitFor(() => OrderSaga.Handled);

// Outgoing-only AddMessageType path: routing to a non-existent queue exercises metadata + serialization only.
await session.Send<OutgoingCommand>("NonExistentQueue", new OutgoingCommand { SomeValue = "outgoing" });

// Unobtrusive message type: AddMessageType was called before the convention was configured, proving that
// generated registration is evaluated against the finalized conventions in trimmed and AOT deployments.
await session.Send<UnobtrusiveCommand>("NonExistentQueue", new UnobtrusiveCommand { SomeValue = "unobtrusive" });

// The endpoint runs with assembly scanning disabled in a trimmed/AOT application, so strict registered-only
// message metadata mode must be active: sending an unregistered message type has to fail with an actionable
// error instead of being registered on demand.
var strictModeVerified = false;
try
{
    await session.SendLocal<UnregisteredMessage>(new UnregisteredMessage());
}
catch (Exception ex)
{
    strictModeVerified = ContainsStrictModeMessage(ex);
}

await endpoint.Stop();

var monitoringQueuePath = Path.Combine(storageDirectory, monitoringQueue);
var metricsReportingError = VerifyMetricsReports(monitoringQueuePath, metricsInstanceId, metricsTimeToBeReceived);
try
{
    Directory.Delete(monitoringQueuePath, recursive: true);
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Failed to delete {monitoringQueuePath}: {ex.Message}");
}

var startupDiagnosticsVerified = false;
if (startupDiagnostics is not null)
{
    using var diagnosticsDocument = JsonDocument.Parse(startupDiagnostics);
    var root = diagnosticsDocument.RootElement;
    startupDiagnosticsVerified = root.TryGetProperty("Endpoint", out _) &&
                                 root.TryGetProperty("Hosting", out _) &&
                                 root.TryGetProperty("Messages", out _) &&
                                 root.TryGetProperty(TrimmedScenarioFeature.DiagnosticsSectionName, out var featureDiagnostics) &&
                                 featureDiagnostics.TryGetProperty("FeatureConfigured", out var featureConfigured) &&
                                 featureConfigured.GetBoolean() &&
                                 root.TryGetProperty("Manifest-MonitoringQueue", out var monitoringQueueDiagnostics) &&
                                 monitoringQueueDiagnostics.GetString() == monitoringQueue;
}

if (!MyHandler.Invoked)
{
    Console.Error.WriteLine("Handler was not invoked.");
    return 1;
}

if (!OrderSaga.Started || !OrderSaga.TimedOut || !OrderSaga.Handled)
{
    Console.Error.WriteLine($"SagaStarted={OrderSaga.Started} SagaTimedOut={OrderSaga.TimedOut} SagaHandled={OrderSaga.Handled}");
    return 2;
}

if (!strictModeVerified)
{
    Console.Error.WriteLine("Strict registered-only message metadata mode was not active.");
    return 3;
}

if (!startupDiagnosticsVerified)
{
    Console.Error.WriteLine("Startup diagnostics did not contain the expected Core, custom feature, and monitoring queue sections.");
    return 4;
}

if (!TrimmedScenarioInstaller.Invoked || !TrimmedScenarioBehavior.Invoked)
{
    Console.Error.WriteLine($"InstallerInvoked={TrimmedScenarioInstaller.Invoked} BehaviorInvoked={TrimmedScenarioBehavior.Invoked}");
    return 5;
}

if (!ReplacesIncomingMessageInstance.Replaced || !MyHandler.ReceivedReplacedInstance || !ReplacesOutgoingMessage.Replaced)
{
    Console.Error.WriteLine($"IncomingReplaced={ReplacesIncomingMessageInstance.Replaced} HandlerReceivedReplacedInstance={MyHandler.ReceivedReplacedInstance} OutgoingReplaced={ReplacesOutgoingMessage.Replaced}");
    return 6;
}

if (metricsReportingError is not null || MyHandler.MetricInstanceId != metricsInstanceId)
{
    Console.Error.WriteLine($"MetricsReportingError={metricsReportingError} HandlerMetricInstanceId={MyHandler.MetricInstanceId}");
    return 7;
}

Console.WriteLine("METRICS-REPORTING-SUCCESS");

Console.WriteLine("TRIM-VALIDATION-SUCCESS");
return 0;

// Reads the reports from the learning transport queue, which stores headers as JSON next to a .bodies folder.
static string? VerifyMetricsReports(string queuePath, string instanceId, TimeSpan timeToBeReceived)
{
    if (!Directory.Exists(queuePath))
    {
        return $"No reports were sent to {queuePath}.";
    }

    var metadataReported = false;
    var reportedMetricTypes = new HashSet<string>();
    foreach (var metadataPath in Directory.EnumerateFiles(queuePath, "*.metadata.txt"))
    {
        using var headersDocument = JsonDocument.Parse(File.ReadAllText(metadataPath));
        var headers = headersDocument.RootElement;
        if (headers.GetProperty("NServiceBus.Metric.InstanceId").GetString() != instanceId ||
            headers.GetProperty("NServiceBus.Transport.Learning.TimeToBeReceived").GetString() != timeToBeReceived.ToString())
        {
            return $"Unexpected instance ID or TTBR headers in {metadataPath}.";
        }

        var messageId = Path.GetFileName(metadataPath)[..^".metadata.txt".Length];
        var body = File.ReadAllBytes(Path.Combine(queuePath, ".bodies", messageId + ".body.txt"));

        if (headers.TryGetProperty(Headers.EnclosedMessageTypes, out var enclosedMessageTypes) &&
            enclosedMessageTypes.GetString() == "NServiceBus.Metrics.EndpointMetadataReport")
        {
            using var metadataDocument = JsonDocument.Parse(body);
            metadataReported |= metadataDocument.RootElement.GetProperty("LocalAddress").GetString() == "TrimmedEndpoint";
        }
        else if (headers.TryGetProperty("NServiceBus.Metric.Type", out var metricType))
        {
            // Each value is tagged with its message type, which the body stores as a UTF-8 string.
            var bodyText = Encoding.UTF8.GetString(body);
            if (bodyText.Contains(nameof(MyCommand)) || bodyText.Contains(nameof(FailsOnceCommand)))
            {
                reportedMetricTypes.Add(metricType.GetString()!);
            }
        }
    }

    string[] expectedMetricTypes = ["ProcessingTime", "CriticalTime", "Retries"];
    if (!metadataReported || !expectedMetricTypes.All(reportedMetricTypes.Contains))
    {
        return $"MetadataReported={metadataReported} ReportedMetricTypes={string.Join(",", reportedMetricTypes)}";
    }

    return null;
}

static async Task WaitFor(Func<bool> condition, int iterations = 150)
{
    for (var i = 0; i < iterations && !condition(); i++)
    {
        await Task.Delay(100);
    }
}

static bool ContainsStrictModeMessage(Exception exception)
{
    for (var current = exception; current is not null; current = current.InnerException)
    {
        if (current.Message.Contains("strict registered-only message metadata mode"))
        {
            return true;
        }
    }

    return false;
}

[Handler]
public class MyHandler : IHandleMessages<MyCommand>
{
    public static bool Invoked;
    public static bool ReceivedReplacedInstance;
    public static string? MetricInstanceId;

    public Task Handle(MyCommand message, IMessageHandlerContext context)
    {
        Invoked = true;
        ReceivedReplacedInstance = message.SomeValue == "replaced";
        MetricInstanceId = context.MessageHeaders.GetValueOrDefault("NServiceBus.Metric.InstanceId");
        return Task.CompletedTask;
    }
}

[Handler]
public class FailsOnceHandler : IHandleMessages<FailsOnceCommand>
{
    public static bool Succeeded;
    static int attempts;

    public Task Handle(FailsOnceCommand message, IMessageHandlerContext context)
    {
        if (Interlocked.Increment(ref attempts) == 1)
        {
            throw new InvalidOperationException("Simulated failure that triggers an immediate retry.");
        }

        Succeeded = true;
        return Task.CompletedTask;
    }
}

public sealed class ReplacesIncomingMessageInstance : IMutateIncomingMessages
{
    public static bool Replaced;

    public Task MutateIncoming(MutateIncomingMessageContext context)
    {
        if (context.Message is MyCommand)
        {
            context.UpdateMessageInstance(new MyCommand { SomeValue = "replaced" });
            Replaced = true;
        }

        return Task.CompletedTask;
    }
}

public sealed class ReplacesOutgoingMessage : IMutateOutgoingMessages
{
    public static bool Replaced;

    public Task MutateOutgoing(MutateOutgoingMessageContext context)
    {
        if (context.OutgoingMessage is OutgoingCommand)
        {
            context.UpdateMessage(new OutgoingCommand { SomeValue = "replaced" });
            Replaced = true;
        }

        return Task.CompletedTask;
    }
}

[Saga]
public class OrderSaga : Saga<OrderSagaData>,
    IAmStartedByMessages<StartOrderCommand>,
    IHandleMessages<HandleOrderCommand>,
    IHandleTimeouts<OrderTimeout>
{
    public static bool Started;
    public static bool Handled;
    public static bool TimedOut;

    protected override void ConfigureHowToFindSaga(SagaPropertyMapper<OrderSagaData> mapper)
    {
        mapper.MapSaga(s => s.OrderId)
            .ToMessage<StartOrderCommand>(m => m.OrderId)
            .ToMessage<HandleOrderCommand>(m => m.OrderId);
    }

    public Task Handle(StartOrderCommand message, IMessageHandlerContext context)
    {
        Started = true;
        return RequestTimeout<OrderTimeout>(context, TimeSpan.FromMilliseconds(300));
    }

    public Task Handle(HandleOrderCommand message, IMessageHandlerContext context)
    {
        Handled = true;
        return Task.CompletedTask;
    }

    public Task Timeout(OrderTimeout state, IMessageHandlerContext context)
    {
        TimedOut = true;
        return Task.CompletedTask;
    }
}

public class OrderSagaData : ContainSagaData
{
    public string OrderId { get; set; } = string.Empty;
}

public class StartOrderCommand : ICommand
{
    public string OrderId { get; set; } = string.Empty;
}

public class HandleOrderCommand : ICommand
{
    public string OrderId { get; set; } = string.Empty;
}

public class OrderTimeout : IMessage;

public class MyCommand : ICommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public class FailsOnceCommand : ICommand;

public class OutgoingCommand : ICommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public class UnregisteredMessage : ICommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public class UnobtrusiveCommand
{
    public string SomeValue { get; set; } = string.Empty;
}

public sealed class TrimmedScenarioFeature : Feature
{
    public const string DiagnosticsSectionName = "TrimmedScenario";

    protected override void Setup(FeatureConfigurationContext context)
    {
        context.AddInstaller<TrimmedScenarioInstaller>();
        context.Pipeline.Register("TrimmedScenarioBehavior", new TrimmedScenarioBehavior(), "Verifies a user-defined behavior under trimming and NativeAOT");
        context.Settings.AddStartupDiagnosticsSection(
            DiagnosticsSectionName,
            new TrimmedScenarioDiagnostics { FeatureConfigured = true },
            TrimmedScenarioJsonContext.Default.TrimmedScenarioDiagnostics);
    }
}

public sealed class TrimmedScenarioInstaller : INeedToInstallSomething
{
    public static bool Invoked;

    public Task Install(string identity, CancellationToken cancellationToken = default)
    {
        Invoked = true;
        return Task.CompletedTask;
    }
}

public sealed class TrimmedScenarioBehavior : Behavior<IOutgoingLogicalMessageContext>
{
    public static bool Invoked;

    public override Task Invoke(IOutgoingLogicalMessageContext context, Func<Task> next)
    {
        Invoked = true;
        return next();
    }
}

public sealed class TrimmedScenarioDiagnostics
{
    public bool FeatureConfigured { get; set; }
}

[JsonSerializable(typeof(MyCommand))]
[JsonSerializable(typeof(FailsOnceCommand))]
[JsonSerializable(typeof(OutgoingCommand))]
[JsonSerializable(typeof(UnobtrusiveCommand))]
[JsonSerializable(typeof(UnregisteredMessage))]
[JsonSerializable(typeof(StartOrderCommand))]
[JsonSerializable(typeof(HandleOrderCommand))]
[JsonSerializable(typeof(OrderTimeout))]
public partial class TrimmedEndpointJsonContext : JsonSerializerContext
{
}

[JsonSerializable(typeof(TrimmedScenarioDiagnostics))]
public partial class TrimmedScenarioJsonContext : JsonSerializerContext
{
}

[JsonSerializable(typeof(OrderSagaData))]
public partial class SagaDataJsonContext : JsonSerializerContext
{
}