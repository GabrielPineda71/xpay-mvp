using Xpay.Api.Services;
using Xpay.Api.Models;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class CarteraPilotoServiceTests
{
    private static CapacidadUsuariosPiloto Piloto => CapacidadUsuariosPiloto.Desde("true", "50", null)!;
    private static CapacidadUsuariosPiloto Apertura => CapacidadUsuariosPiloto.Desde("true", "50", "true")!;
    private static CarteraPilotoService.Evidencia Lista => new(true, true, true, true, true, true, true, true, true, true, false, false, 0);

    [Theory]
    [InlineData(null, "true", "50")]
    [InlineData("True", "true", "50")]
    [InlineData("true", "TRUE", "50")]
    [InlineData("true", "true", "0")]
    [InlineData("true", "true", "-1")]
    [InlineData("true", "true", "1.5")]
    [InlineData("true", "true", "2147483648")]
    public void ConfiguracionIncompletaOAmbiguaNoHabilita(string? consultas, string alta, string maximo) =>
        Assert.Null(CarteraPilotoService.Capacidad(consultas, alta, maximo));

    [Theory]
    [InlineData("1", 1)]
    [InlineData("50", 50)]
    [InlineData("500", 50)]
    public void SinAperturaConfiguracionNuncaAdmiteMasDeCincuenta(string maximo, int esperado) =>
        Assert.Equal(esperado, CarteraPilotoService.Capacidad("true", "true", maximo)!.Limite);

    [Fact]
    public void CuentaVerificadaPersonalObligatoriaAunqueYaEsteHabilitada()
    {
        foreach (var e in new[] { Lista with { CuentaActiva=false }, Lista with { CorreoVerificado=false },
            Lista with { ClaveVigente=false }, Lista with { RolPersonal=false } })
        {
            var r = CarteraPilotoService.Evaluar(e with { Habilitado=true }, Piloto);
            Assert.False(r.Disponible); Assert.True(r.Habilitado); Assert.Equal("NO_DISPONIBLE", r.Estado);
        }
    }

    [Fact]
    public void DistingueIdentidadPendienteDeAutorizacionBiometricaAusenteSinHabilitar()
    {
        Assert.Equal("IDENTIDAD_REQUERIDA", CarteraPilotoService.Evaluar(Lista with { IdentidadVeriff=false }, Piloto).Estado);
        var consentimiento = CarteraPilotoService.Evaluar(Lista with { Biometria=false }, Piloto);
        Assert.Equal("AUTORIZACION_BIOMETRICA_REQUERIDA", consentimiento.Estado);
        Assert.False(consentimiento.Disponible); Assert.False(consentimiento.Habilitado);
        Assert.False(consentimiento.RequierePrimerApellido);
    }

    [Fact]
    public void WalletActivaYPasosPublicosNoSeOmiten()
    {
        foreach (var e in new[] { Lista with { WalletActiva=false }, Lista with { PreparacionPublica=false } })
            Assert.False(CarteraPilotoService.Evaluar(e, Piloto).Disponible);
    }

    [Fact]
    public void ApellidoExplicitoFaltanteSeDistingueDeIdentidadIncompatible()
    {
        var falta = CarteraPilotoService.Evaluar(Lista with { PrimerApellidoPresente=false }, Piloto);
        Assert.True(falta.RequierePrimerApellido); Assert.False(falta.Disponible); Assert.Equal("REQUIERE_PRIMER_APELLIDO", falta.Estado);
        var distinto = CarteraPilotoService.Evaluar(Lista with { PrimerApellidoCompatible=false }, Piloto);
        Assert.False(distinto.RequierePrimerApellido); Assert.Equal("IDENTIDAD_REQUERIDA", distinto.Estado);
    }

    [Fact]
    public void SegundoApellidoDeclaradoDiscordanteNoPermiteHabilitar()
    {
        var persona = new Persona { PrimerApellido="PINEDA", SegundoApellido="LOPEZ", ApellidoVerificadoCompleto="PINEDA GARCIA" };
        var compatible = CarteraPilotoService.ApellidoCompatible(persona);
        Assert.False(compatible);
        var estado = CarteraPilotoService.Evaluar(Lista with { PrimerApellidoCompatible=compatible, Plazas=49 }, Piloto);
        Assert.False(estado.Disponible); Assert.False(estado.Habilitado);
        Assert.Equal("IDENTIDAD_REQUERIDA", estado.Estado);
        Assert.False(estado.RequierePrimerApellido);
    }

    [Theory]
    [InlineData("De la Hoz", "García", "DE LA HOZ GARCÍA")]
    [InlineData("Pineda", null, "PINEDA GARCIA")]
    public void ApellidosCompatiblesConservanLaElegibilidad(string primero, string? segundo, string completo)
    {
        var persona = new Persona { PrimerApellido=primero, SegundoApellido=segundo, ApellidoVerificadoCompleto=completo };
        var compatible = CarteraPilotoService.ApellidoCompatible(persona);
        Assert.True(compatible);
        Assert.True(CarteraPilotoService.Evaluar(Lista with { PrimerApellidoCompatible=compatible }, Piloto).Disponible);
    }

    [Fact]
    public void FronteraCapacidadYaContadaNoConsumeSegundaPlaza()
    {
        Assert.True(CarteraPilotoService.Evaluar(Lista with { Plazas=49 }, Piloto).Disponible);
        Assert.Equal("PILOTO_LLENO", CarteraPilotoService.Evaluar(Lista with { Plazas=50 }, Piloto).Estado);
        Assert.True(CarteraPilotoService.Evaluar(Lista with { Plazas=50, OcupaPlaza=true }, Piloto).Disponible);
        var replay = CarteraPilotoService.Evaluar(Lista with { Plazas=50, OcupaPlaza=true, Habilitado=true }, Piloto);
        Assert.True(replay.Disponible && replay.Habilitado); Assert.Equal("HABILITADO", replay.Estado);
    }

    [Fact]
    public void LimiteInvalidoNoPermiteAltaNiReplay()
    {
        foreach (var maximo in new[] { "0", "-1", "invalido" })
            Assert.False(CarteraPilotoService.Evaluar(Lista with { Habilitado=true },
                CapacidadUsuariosPiloto.Desde("true", maximo, null)).Disponible);
    }

    [Theory]
    [InlineData(51)]
    [InlineData(200)]
    public void AperturaAdmiteNuevoTitularElegibleDespuesDeCincuenta(int numeroTitular)
    {
        var evidencia = Lista with { Plazas=numeroTitular-1 };
        Assert.Equal("PILOTO_LLENO", CarteraPilotoService.Evaluar(evidencia, Piloto).Estado);
        var abierto = CarteraPilotoService.Evaluar(evidencia, Apertura);
        Assert.True(abierto.Disponible);
        Assert.False(abierto.Habilitado); // La lectura no escribe pertenencia ni concede crédito.
        Assert.Equal("DISPONIBLE", abierto.Estado);
    }

    [Fact]
    public void AperturaConservaTodosLosRequisitosPersonales()
    {
        foreach (var incompleta in new[] {
            Lista with { CuentaActiva=false }, Lista with { CorreoVerificado=false },
            Lista with { ClaveVigente=false }, Lista with { RolPersonal=false },
            Lista with { IdentidadVeriff=false }, Lista with { Biometria=false },
            Lista with { WalletActiva=false }, Lista with { PreparacionPublica=false },
            Lista with { PrimerApellidoPresente=false }, Lista with { PrimerApellidoCompatible=false } })
        {
            var resultado = CarteraPilotoService.Evaluar(incompleta with { Plazas=199, Habilitado=true }, Apertura);
            Assert.False(resultado.Disponible);
            Assert.True(resultado.Habilitado);
        }
    }

    [Theory]
    [InlineData(null, "true")]
    [InlineData("false", "true")]
    [InlineData("True", "true")]
    [InlineData("true", null)]
    [InlineData("true", "false")]
    [InlineData("true", "True")]
    public void AperturaNoReemplazaInterruptoresDeConsultaOAlta(string? consultas, string? alta)
    {
        var capacidad = CarteraPilotoService.Capacidad(consultas, alta, "50", "true");
        Assert.Null(capacidad);
        Assert.False(CarteraPilotoService.Evaluar(Lista with { Habilitado=true }, capacidad).Disponible);
    }
}
