using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

namespace Ctrack.Api;

/// <summary>
/// The web app's own files, which are in the image beside this program, and the headers every answer carries. What is in front (Caddy, or
/// somebody's own web server) only has to pass requests on (docs/deployment.md).
/// </summary>
public static class WebPages
{
    /// <summary>What the browser may load and where it may send things: web/csp.txt, which the tests in the browser run under too.</summary>
    public static readonly string Policy = Read();

    public static void UseWebPages(this WebApplication app)
    {
        app.Use((ctx, next) =>
        {
            var h = ctx.Response.Headers;
            h.XContentTypeOptions = "nosniff";
            h.XFrameOptions = "DENY";
            h["Referrer-Policy"] = "strict-origin-when-cross-origin";
            h["Permissions-Policy"] = "camera=(self), microphone=(), geolocation=()";
            h.ContentSecurityPolicy = Policy;
            return next(ctx);
        });

        // Not there in development and in tests: vite serves them then.
        var root = app.Configuration["Pages:Path"] is { Length: > 0 } set ? set : "/app/web";
        if (!File.Exists(Path.Combine(root, "index.html"))) return;
        var files = new PhysicalFileProvider(root);
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".mjs"] = "text/javascript";
        types.Mappings[".webmanifest"] = "application/manifest+json";
        app.UseWhen(ctx => !IsBackend(ctx.Request.Path) && (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method)), pages =>
        {
            pages.Use((ctx, next) =>
            {
                // Every address of the app is the same page. A missing script or style is an error, not that page.
                var path = ctx.Request.Path;
                if (!path.StartsWithSegments("/assets") && !files.GetFileInfo(path.Value ?? "/").Exists) ctx.Request.Path = "/index.html";
                return next(ctx);
            });
            pages.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = files,
                ContentTypeProvider = types,
                ServeUnknownFileTypes = true, // the character maps of the PDF viewer; all of it comes from our own build
                DefaultContentType = "application/octet-stream",
                // Names in assets/ change with their contents. Everything else is asked for again every time (cheap when unchanged): an old
                // page would load scripts that a release has removed.
                OnPrepareResponse = c => c.Context.Response.Headers.CacheControl =
                    c.Context.Request.Path.StartsWithSegments("/assets") ? "public, max-age=31536000, immutable" : "no-cache",
            });
            pages.Run(ctx => { ctx.Response.StatusCode = StatusCodes.Status404NotFound; return Task.CompletedTask; });
        });
    }

    /// <summary>"/agent/..." is for programs, "/agents" would be a page.</summary>
    private static bool IsBackend(PathString path) =>
        path.StartsWithSegments("/api") || path.StartsWithSegments("/auth") || path.StartsWithSegments("/agent") || path.StartsWithSegments("/health");

    private static string Read()
    {
        using var s = new StreamReader(typeof(WebPages).Assembly.GetManifestResourceStream("csp.txt") ?? throw new InvalidOperationException("csp.txt is not in the program"));
        return s.ReadToEnd().Trim();
    }
}
