using System.Data;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace Xpay.Tools;

// Shared only by the schema operator and SQL verification tests. No server,
// authentication, cloud transport, CLI, business action or secret exists here.
internal static class TesoreriaSchemaAudit
{
 internal const string CoreResource="Xpay.Tools.TesoreriaSchemaAudit.cs";
 internal const string ProjectionResource="Xpay.Tools.TesoreriaSchemaAudit.SchemaProjection.sql";
 internal sealed class SchemaRejected(string code):Exception { internal string Code {get;}=code; }
 private static void Need(bool value,string code){if(!value)throw new SchemaRejected(code);}
 private static string Sha(byte[] value)=>Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
 private static bool Pin(string x)=>x.Length==64&&x.All(char.IsAsciiHexDigit)&&x.Any(c=>c!='0');
 private static string Q(string value)=>"["+value.Replace("]","]]")+"]";
 private static SqlCommand Cmd(SqlConnection c,SqlTransaction? tx,string sql)=>new(sql,c,tx){CommandTimeout=30};
 private static byte[] Embedded(string name)
 {
  using var input=Assembly.GetExecutingAssembly().GetManifestResourceStream(name);Need(input is not null,"SHARED_EMBEDDED_RESOURCE_REQUIRED");
  using var memory=new MemoryStream();input!.CopyTo(memory);Need(memory.Length is >0 and <262144,"BOUNDED_SHARED_RESOURCE_REQUIRED");return memory.ToArray();
 }
 internal static string SourceSha256()=>Sha(Encoding.UTF8.GetBytes(CoreResource+":"+Sha(Embedded(CoreResource))+"\n"+ProjectionResource+":"+Sha(Embedded(ProjectionResource))+"\n"));
 private static async Task<long> Number(SqlConnection c,SqlTransaction? tx,string sql,CancellationToken ct){using var cmd=Cmd(c,tx,sql);var value=await cmd.ExecuteScalarAsync(ct);Need(value is not null&&value is not DBNull,"EXACT_SCALAR_REQUIRED");return Convert.ToInt64(value);}
 internal static readonly string[] NewTables=["tesoreria_presupuestos","tesoreria_presupuesto_revisiones","tesoreria_gastos","tesoreria_gasto_lineas","tesoreria_destinos","tesoreria_intentos_pago","tesoreria_reservas","tesoreria_retenciones","tesoreria_control_cuenta","tesoreria_aportes","tesoreria_enforcement"];
 internal static readonly string[] CatalogCodes=["410106","230104","230105"];
 internal static readonly string[] RequiredOld=["usuarios","personas","wallets","wallet_saldos","wallet_movimientos","ledger_cuentas","ledger_movimientos","ledger_transacciones","wallet_recargas_breb_inbox","passport_inbound_asignaciones","passport_breb_retiros","comercio_pasarela_pagos","unidades_negocio","cuentas_operativas"];
 internal sealed record RowProof(long Count,string Hash);
 internal sealed record Snapshot(SortedDictionary<string,RowProof> Rows,SortedDictionary<string,string> CatalogRows,string SchemaSha256,int NewTables,long BusinessRows,long BootstrapRows,long? Generation,bool? Latch);
 private static async Task<RowProof> Rows(SqlConnection c,SqlTransaction? tx,string table,string where,CancellationToken ct)
 {
  var hold=tx is null?"":" WITH(HOLDLOCK)";
  var sql="SELECT COUNT_BIG(*),LOWER(CONVERT(VARCHAR(64),HASHBYTES('SHA2_256',COALESCE(STRING_AGG(CONVERT(NVARCHAR(MAX),row_hash),N'') WITHIN GROUP(ORDER BY row_hash),N'')),2)) FROM (SELECT LOWER(CONVERT(VARCHAR(64),HASHBYTES('SHA2_256',(SELECT r.* FOR JSON PATH,INCLUDE_NULL_VALUES,WITHOUT_ARRAY_WRAPPER)),2)) row_hash FROM dbo."+Q(table)+" r"+hold+where+") hashed";
  using var cmd=Cmd(c,tx,sql);await using var reader=await cmd.ExecuteReaderAsync(ct);Need(await reader.ReadAsync(ct)&&reader.FieldCount==2&&!reader.IsDBNull(0)&&!reader.IsDBNull(1),"PRESERVATION_PROJECTION_REQUIRED");
  var count=reader.GetInt64(0);var sha=reader.GetString(1);Need(count is >=0 and <=500000&&Pin(sha),"BOUNDED_TABLE_REQUIRED");return new(count,sha);
 }
 internal static async Task<Snapshot> ReadAsync(SqlConnection c,SqlTransaction? tx,CancellationToken ct)
 {
  var names=new List<string>();using(var cmd=Cmd(c,tx,"SELECT name FROM sys.tables WHERE schema_id=SCHEMA_ID('dbo') AND is_ms_shipped=0 ORDER BY name"))await using(var reader=await cmd.ExecuteReaderAsync(ct))while(await reader.ReadAsync(ct))names.Add(reader.GetString(0));
  Need(names.Count is >=95 and <=300&&RequiredOld.All(names.Contains),"COMPLETE_EXISTING_FINANCIAL_SCHEMA_REQUIRED");
  var rows=new SortedDictionary<string,RowProof>(StringComparer.Ordinal);
  foreach(var n in names.Where(n=>!NewTables.Contains(n)))
   rows.Add(n,await Rows(c,tx,n,n=="ledger_cuentas"?" WHERE NOT(r.codigo IN('410106','230104','230105') AND r.id_unidad_negocio IN(SELECT id_unidad_negocio FROM dbo.unidades_negocio WHERE codigo='XPAY_COL'))":"",ct));
  var catalog=new SortedDictionary<string,string>(StringComparer.Ordinal);
  foreach(var code in CatalogCodes){var proof=await Rows(c,tx,"ledger_cuentas"," WHERE r.codigo='"+code+"' AND r.id_unidad_negocio IN(SELECT id_unidad_negocio FROM dbo.unidades_negocio WHERE codigo='XPAY_COL')",ct);Need(proof.Count is 0 or 1,"UNIQUE_CATALOGUE_REQUIRED");if(proof.Count==1)catalog.Add(code,proof.Hash);}
  string schema;using(var cmd=Cmd(c,tx,new UTF8Encoding(false,true).GetString(Embedded(ProjectionResource)))){var text=await cmd.ExecuteScalarAsync(ct) as string;Need(text is not null&&text.Length is >100 and <5000000,"SCHEMA_PROJECTION_REQUIRED");schema=Sha(Encoding.UTF8.GetBytes(text!));}
  var number=names.Count(NewTables.Contains);long money=0,bootstrap=0;foreach(var n in names.Where(NewTables.Contains)){var count=await Number(c,tx,"SELECT COUNT_BIG(*) FROM dbo."+Q(n)+(tx is null?"":" WITH(HOLDLOCK)"),ct);if(n is "tesoreria_control_cuenta" or "tesoreria_enforcement")bootstrap+=count;else money+=count;}
  long? version=names.Contains("tesoreria_control_cuenta")?await Number(c,tx,"SELECT version FROM dbo.tesoreria_control_cuenta WHERE id_control=1",ct):null;
  bool? latch=names.Contains("tesoreria_enforcement")?await Number(c,tx,"SELECT CAST(activada AS bigint) FROM dbo.tesoreria_enforcement WHERE id_control=1",ct)==1:null;
  return new(rows,catalog,schema,number,money,bootstrap,version,latch);
 }
 internal static bool SameRows(Snapshot a,Snapshot b)=>a.Rows.Count==b.Rows.Count&&a.Rows.All(x=>b.Rows.TryGetValue(x.Key,out var value)&&value==x.Value)&&a.CatalogRows.All(x=>b.CatalogRows.TryGetValue(x.Key,out var value)&&value==x.Value);
 internal static bool Closed(Snapshot s)=>s.NewTables==11&&s.BusinessRows==0&&s.BootstrapRows==2&&s.Generation==0&&s.Latch==false&&s.CatalogRows.Count==3;
 internal static string Digest(Snapshot s)=>Sha(JsonSerializer.SerializeToUtf8Bytes(s.Rows));
 internal static async Task ValidateCataloguesAsync(SqlConnection c,SqlTransaction tx,CancellationToken ct)
 {
  var count=await Number(c,tx,"SELECT COUNT_BIG(*) FROM dbo.ledger_cuentas l JOIN dbo.unidades_negocio u ON u.id_unidad_negocio=l.id_unidad_negocio WHERE u.codigo COLLATE Latin1_General_100_BIN2='XPAY_COL' AND u.estado='ACTIVA' AND l.permite_movimiento=1 AND l.estado='ACTIVA' AND((l.codigo='410106' AND l.nombre=N'Gasto operativo pendiente de clasificación' AND l.tipo_cuenta='GASTO' AND l.subtipo_cuenta='TESORERIA_GASTOS' AND l.naturaleza='D') OR(l.codigo='230104' AND l.nombre=N'Retenciones gastos Tesorería' AND l.tipo_cuenta='PASIVO' AND l.subtipo_cuenta='TESORERIA_RETENCIONES' AND l.naturaleza='C') OR(l.codigo='230105' AND l.nombre=N'Préstamos de socios declarados' AND l.tipo_cuenta='PASIVO' AND l.subtipo_cuenta='TESORERIA_PRESTAMO_SOCIOS' AND l.naturaleza='C'))",ct);
  Need(count==3,"EXACT_THREE_CATALOGUES_REQUIRED");
 }

 internal static void ExigirPreservacion(Snapshot before,Snapshot after,bool requireClosed)
 {
  Need(SameRows(before,after)&&before.SchemaSha256==after.SchemaSha256&&(!requireClosed||Closed(after)),"PREEXISTING_DATA_CHANGED_ROLLBACK_REQUIRED");
 }
 internal static async Task EjecutarBatchesAsync(SqlConnection connection,SqlTransaction transaction,IReadOnlyList<string> reviewedBatches,CancellationToken ct)
 {
  Need(reviewedBatches.Count==5&&transaction.Connection==connection,"FIVE_REVIEWED_BATCHES_AND_OUTER_TRANSACTION_REQUIRED");
  Need(await Number(connection,transaction,"SELECT @@TRANCOUNT",ct)==1,"OUTER_TRANSACTION_REQUIRED");
  foreach(var sql in reviewedBatches)
  {
   using var command=Cmd(connection,transaction,sql);await command.ExecuteNonQueryAsync(ct);
   Need(await Number(connection,transaction,"SELECT @@TRANCOUNT",ct)==1,"OUTER_TRANSACTION_LOST");
  }
 }
}
