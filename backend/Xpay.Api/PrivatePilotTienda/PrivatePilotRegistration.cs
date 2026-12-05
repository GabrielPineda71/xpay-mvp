using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;

namespace Xpay.Api.PrivatePilotTienda;

public static class PrivatePilotRegistration
{
    public static IServiceCollection AddPrivatePilotTienda(this IServiceCollection services,IConfiguration configuration)
    {
        services.AddSingleton<PrivatePilotPolicy>();services.AddScoped<IPrivatePilotAccess,PrivatePilotAccess>();
        services.AddScoped<PrivatePilotCookieEvents>();
        services.AddDbContext<PrivatePilotDbContext>(o=>o.UseSqlServer(configuration.GetConnectionString("XpayConnection")));
        services.AddHttpClient<IPrivatePilotClient,PrivatePilotClient>()
            .ConfigurePrimaryHttpMessageHandler(()=>new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false});
        services.AddScoped<PrivatePilotStore>();services.AddHostedService<PrivatePilotWorker>();
        // Add only a named scheme. The existing default bearer authentication is unchanged.
        services.AddAuthentication().AddCookie(PrivatePilotPolicy.Scheme,o=>
        {
            o.Cookie.Name=PrivatePilotPolicy.Cookie;o.Cookie.HttpOnly=true;o.Cookie.SecurePolicy=CookieSecurePolicy.Always;
            o.Cookie.SameSite=SameSiteMode.Strict;o.Cookie.Path="/";o.Cookie.MaxAge=TimeSpan.FromMinutes(15);
            o.ExpireTimeSpan=TimeSpan.FromMinutes(15);o.SlidingExpiration=false;o.EventsType=typeof(PrivatePilotCookieEvents);
        });
        services.AddCors(o=>o.AddPolicy(PrivatePilotPolicy.CorsPolicy,p=>p.WithOrigins(PrivatePilotPolicy.Frontend)
            .WithMethods("POST").WithHeaders("Authorization","Content-Type").AllowCredentials()));
        services.AddRateLimiter(o=>o.AddPolicy("PrivatePilotCreatePolicy",http=>RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString()??"unknown",_=>new FixedWindowRateLimiterOptions
            {PermitLimit=2,Window=TimeSpan.FromMinutes(1),QueueLimit=0})));
        return services;
    }
}
