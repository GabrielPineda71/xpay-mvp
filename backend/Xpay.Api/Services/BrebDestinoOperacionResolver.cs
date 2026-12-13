using System.Globalization;
using System.Text.RegularExpressions;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
namespace Xpay.Api.Services;

internal static class BrebDestinoOperacionResolver
{
    internal static string NormalizarValorAutomatico(string? value)
    {
        var v=value?.Trim()??"";
        // Preserve leading zeroes, @, + and casing for the directory lookup.
        // No format classification: PHONE/ID/BCODE may overlap numerically.
        if(v.Length is <1 or >Common.EmailNormalizador.LongitudMaxima||v.Any(c=>c<=' '||c>'~'))
            throw new InvalidOperationException("Revisa el formato de la llave Bre-B.");
        return v;
    }

    internal static PassportBrebDestinoOperacion ConstruirAutomatico(PassportResolveKeyResponse r,string value,
        string customer,long actor,long wallet,string subject,long? merchant,decimal amount,DateTime now)
    {
        if(r is null||!string.Equals(r.CustomerId,customer,StringComparison.Ordinal))
            throw new InvalidOperationException("No pudimos confirmar el destinatario de esta llave.");
        if(r.Key is null||r.Key.KeyType is null
            ||!Enum.GetNames<PassportKeyType>().Contains(r.Key.KeyType,StringComparer.Ordinal)
            ||!Enum.TryParse<PassportKeyType>(r.Key.KeyType,out var t)||!Enum.IsDefined(t))
            throw new InvalidOperationException("No pudimos confirmar el tipo de esta llave.");
        // Only the provider chooses the type. Canonicalize the original input
        // under that type and reuse all existing recipient/scope/expiry guards.
        var normalized=Normalizar(r.Key.KeyType,NormalizarValorAutomatico(value)).Value;
        return Construir(r,t,normalized,customer,actor,wallet,subject,merchant,amount,now);
    }

    internal static (PassportKeyType Type,string Value) Normalizar(string? type,string? value)
    {
        if(string.IsNullOrWhiteSpace(type)||!Enum.GetNames<PassportKeyType>().Contains(type.Trim().ToUpperInvariant(),StringComparer.Ordinal)
            ||!Enum.TryParse<PassportKeyType>(type.Trim().ToUpperInvariant(),out var t)||!Enum.IsDefined(t))
            throw new InvalidOperationException("Elige un tipo de llave válido.");
        var v=value?.Trim()??"";
        var valid=t switch{
            PassportKeyType.ID=>v.Length is >=5 and <=20&&v.All(char.IsAsciiDigit),
            PassportKeyType.PHONE=>v.Length is >=7 and <=15&&v.TrimStart('+').All(char.IsAsciiDigit)&&v.Count(c=>c=='+')<2,
            PassportKeyType.EMAIL=>Common.EmailNormalizador.TryNormalizar(v,out _),
            PassportKeyType.ALPHA=>BrebKeyValue.NormalizeAlpha(v) is not null,
            PassportKeyType.BCODE=>v.Length is >=8 and <=50&&v.All(c=>char.IsAsciiLetterOrDigit(c)||c=='-'),_=>false};
        if(!valid)throw new InvalidOperationException("Revisa el formato de la llave Bre-B.");
        if(t==PassportKeyType.ALPHA)v=BrebKeyValue.NormalizeAlpha(v)!;
        if(t==PassportKeyType.EMAIL)v=v.ToLowerInvariant();
        return(t,v);
    }
    internal static PassportBrebDestinoOperacion Construir(PassportResolveKeyResponse r,PassportKeyType t,string value,
        string customer,long actor,long wallet,string subject,long? merchant,decimal amount,DateTime now)
    {
        // Never turn HTTP success or an empty beneficiary object into confirmation.
        if(string.IsNullOrWhiteSpace(r.Id)||r.Id.Length>100||r.Owner is null||r.Account is null||r.Participant is null
            ||string.IsNullOrWhiteSpace(r.Owner.IdentificationNumber)||string.IsNullOrWhiteSpace(r.Owner.IdentificationType)
            ||string.IsNullOrWhiteSpace(r.Participant.Name)||r.Participant.Name.Length>150
            ||string.IsNullOrWhiteSpace(r.Account.AccountNumber)||string.IsNullOrWhiteSpace(r.Account.AccountType)
            ||r.CustomerId is not null&&!string.Equals(r.CustomerId,customer,StringComparison.Ordinal)
            ||r.ExpiresAt is null||!Regex.IsMatch(r.ExpiresAt,@"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})\z",RegexOptions.CultureInvariant)
            ||!DateTime.TryParse(r.ExpiresAt,CultureInfo.InvariantCulture,DateTimeStyles.AdjustToUniversal|DateTimeStyles.AssumeUniversal,out var expiry)
            ||expiry<=now)throw new InvalidOperationException("No pudimos confirmar el destinatario de esta llave.");
        if(r.Key is null||!Enum.TryParse<PassportKeyType>(r.Key.KeyType,true,out var echoed)||echoed!=t)
            throw new InvalidOperationException("La respuesta no corresponde a la llave consultada.");
        var echoedValue=Normalizar(r.Key.KeyType,r.Key.KeyValue).Value;
        if(BrebKeyValue.ComputeHash(echoedValue)!=BrebKeyValue.ComputeHash(value))
            throw new InvalidOperationException("La respuesta no corresponde a la llave consultada.");
        var name=string.IsNullOrWhiteSpace(r.Owner.BusinessName)?r.Owner.FirstName:r.Owner.BusinessName;
        if(string.IsNullOrWhiteSpace(name))throw new InvalidOperationException("No pudimos confirmar el titular de esta llave.");
        var first=name.Trim().Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries)[0];
        return new(){IdDestinoOperacion=Guid.NewGuid(),IdUsuarioActor=actor,IdWallet=wallet,TipoSujeto=subject,IdComercio=merchant,
            Monto=amount,Moneda="COP",KeyType=t.ToString(),KeyValueHash=BrebKeyValue.ComputeHash(value),KeyValueMasked=Mask(value),
            TitularNombreMasked=first[..Math.Min(first.Length,90)]+" ***",EntidadFinanciera=r.Participant.Name.Trim(),CuentaMasked=Mask(r.Account.AccountNumber),
            PassportResolutionId=r.Id,FechaCreacion=now,FechaExpiracion=expiry<now.AddMinutes(5)?expiry:now.AddMinutes(5)};
    }
    private static string Mask(string x)=>x.Length<=4?"***":"***"+x[^4..];
    internal static PreparacionEnvioBrebResponse Response(PassportBrebDestinoOperacion d)=>new(d.IdDestinoOperacion,d.Monto,d.Moneda,d.KeyType,d.KeyValueMasked,
        d.TitularNombreMasked,d.EntidadFinanciera,d.CuentaMasked,DateTime.SpecifyKind(d.FechaExpiracion,DateTimeKind.Utc));
}
