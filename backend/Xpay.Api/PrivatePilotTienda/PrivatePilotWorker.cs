namespace Xpay.Api.PrivatePilotTienda;

public sealed class PrivatePilotWorker(IServiceScopeFactory scopes,PrivatePilotPolicy policy,ILogger<PrivatePilotWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(20));
        do
        {
            if(policy.TryGet(out _))
            {
                try{await using var scope=scopes.CreateAsyncScope();await scope.ServiceProvider.GetRequiredService<PrivatePilotStore>().ProcesarTrabajosAsync(ct);}
                catch(OperationCanceledException)when(ct.IsCancellationRequested){return;}
                catch{logger.LogWarning("PRIVATE_PILOT_STORE: confirmación pendiente; recuperación por el mismo intento.");}
            }
        }while(!ct.IsCancellationRequested&&await timer.WaitForNextTickAsync(ct));
    }
}
