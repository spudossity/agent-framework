using AgentSdk.Contracts;
using Temporalio.Converters;

namespace AgentSdk.Temporal;

public static class TemporalDataConverter
{
    public static DataConverter Instance { get; } =
        new(new DefaultPayloadConverter(JsonDefaults.Options), new DefaultFailureConverter());
}
