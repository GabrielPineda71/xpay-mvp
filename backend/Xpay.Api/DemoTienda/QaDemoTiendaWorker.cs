namespace Xpay.Api.DemoTienda;

public sealed class QaDemoTiendaWorker(IServiceScopeFactory scopes,QaDemoTiendaPolicy policy,
    ILogger<QaDemoTiendaWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(20));
        do
        {
            if(policy.TryGet(out _))
            {
                try {await using var scope=scopes.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<QaDemoTiendaService>().ProcesarTrabajosAsync(ct);}
                catch(OperationCanceledException)when(ct.IsCancellationRequested){return;}
                catch{logger.LogWarning("QA_DEMO_STORE: confirmación pendiente; se consultará el mismo intento.");}
            }
        }while(!ct.IsCancellationRequested && await timer.WaitForNextTickAsync(ct));
    }
}
