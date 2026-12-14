namespace NServiceBus.Metrics.ServiceControl.ServiceControlReporting;

using System.Text.Json.Serialization;

[JsonSerializable(typeof(EndpointMetadata))]
[JsonSerializable(typeof(string))]
partial class ReportingSerializationContext : JsonSerializerContext;