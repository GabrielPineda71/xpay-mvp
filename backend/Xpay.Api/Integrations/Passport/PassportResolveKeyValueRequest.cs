using System.Text.Json.Serialization;

namespace Xpay.Api.Integrations.Passport;

// Resolve alone permits omitting key_type. Keep this DTO separate from
// CreateKey/typed resolution so an absent type never becomes ID or JSON null.
// Contains recipient information: do not log the request or its generated ToString.
public sealed record PassportResolveKeyValueRequest(
    [property: JsonPropertyName("customer_id")] string CustomerId,
    [property: JsonPropertyName("key")] PassportKeyValueRequest Key);

public sealed record PassportKeyValueRequest(
    [property: JsonPropertyName("key_value")] string KeyValue);
