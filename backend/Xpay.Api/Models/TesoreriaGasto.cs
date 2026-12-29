namespace Xpay.Api.Models;

public sealed class TesoreriaGasto
{
    public Guid IdGasto { get; set; }
    public long IdCuentaOperativa { get; set; }
    public long IdUsuarioActor { get; set; }
    public byte[] RequestHash { get; set; } = [];
    public long Version { get; set; } = 1;
    public string Estado { get; set; } = "BORRADOR";
    public string Moneda { get; set; } = "COP";
    public decimal TotalBase { get; set; }
    public decimal TotalImpuestos { get; set; }
    public decimal TotalRetenciones { get; set; }
    public decimal NetoProveedor { get; set; }
    public decimal ReservaBruta { get; set; }
    public DateTime FechaCreacion { get; set; }
    public DateTime FechaActualizacion { get; set; }
}

public sealed class TesoreriaGastoLinea
{
    public Guid IdGasto { get; set; }
    public int Orden { get; set; }
    public string Concepto { get; set; } = "";
    public decimal Base { get; set; }
    public decimal Impuestos { get; set; }
    public decimal Retenciones { get; set; }
    public decimal Bruto { get; set; }
    public decimal Neto { get; set; }
}
