using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;

namespace Tockoo.Web;

public static class Dashboard
{
    /// <summary>Serves the dashboard from resources inside this assembly, so any host can carry it without extra files.</summary>
    public static void UseDashboard(this IApplicationBuilder app)
    {
        var config = app.ApplicationServices.GetRequiredService<IConfiguration>();
        var log = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("Tockoo.Web");
        Appearance.Read(config, problem => log.LogWarning("{Problem}", problem));
        app.Use((c, next) =>
        {
            if (!c.Request.Path.Equals("/environment.js") || !HttpMethods.IsGet(c.Request.Method)) return next();
            // Read every time: the settings file is watched, so a change shows on the next page load without a restart.
            c.Response.ContentType = "text/javascript; charset=utf-8";
            c.Response.Headers.CacheControl = "no-store";
            return c.Response.WriteAsync(Appearance.Read(config).Script());
        });
        var files = new ManifestEmbeddedFileProvider(typeof(Dashboard).Assembly, "wwwroot");
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files, OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });
    }
}
