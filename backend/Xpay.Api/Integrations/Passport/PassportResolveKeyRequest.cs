using System.Text.Json.Serialization;

namespace Xpay.Api.Integrations.Passport;

// XPAY-324 — body de POST /v1/resolve-key (contrato confirmado vía
// docs.passportfintech.com/EN/resolve-key, XPAY-310, y consistente con la
// estructura real observada en Sandbox durante el diagnóstico previo).
//
// `Key` reutiliza PassportKeyRequest (ya existente, definido en
// PassportCreateKeyRequest.cs) — mismo shape exacto (key_type/key_value)
// confirmado por coincidencia de campos, no por semejanza de nombre.
//
// Typed compatibility path. Resolve permits omitting key_type, unlike Create
// Key; PassportResolveKeyValueRequest is the separate type-free request.
// This DTO retains its explicit enum so existing consumers and CreateKey's
// shared PassportKeyRequest never silently default an absent type to ID.
//
// customer_id: confirmado como UUID por la documentación oficial, mandatory.
//
// Nunca se loguea una instancia de este record (contiene key_value, que
// puede ser PII según el key_type, y un customer_id).
public sealed record PassportResolveKeyRequest(
    [property: JsonPropertyName("customer_id")] string CustomerId,
    [property: JsonPropertyName("key")]         PassportKeyRequest Key);
