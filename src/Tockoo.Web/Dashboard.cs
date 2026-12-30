using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.FileProviders;

namespace Tockoo.Web;

public static class Dashboard
{
    /// <summary>Serves the dashboard from resources inside this assembly, so any host can carry it without extra files.</summary>
    public static void UseDashboard(this IApplicationBuilder app)
    {
        var files = new ManifestEmbeddedFileProvider(typeof(Dashboard).Assembly, "wwwroot");
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files, OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });
    }
}
