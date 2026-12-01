using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.FileProviders;
using ModelSync.Core;
using ModelSync.Server.Services;

var builder = WebApplication.CreateBuilder(args);

// The gRPC endpoint speaks HTTP/2 without TLS (h2c) on 5001; the dashboard is
// plain HTTP/1.1 on 5000. Explicit URLs (tests, --urls) override this.
if (builder.WebHost.GetSetting("urls") is null or "")
{
    builder.WebHost.ConfigureKestrel(kestrel =>
    {
        kestrel.ListenAnyIP(5000, listen => listen.Protocols = HttpProtocols.Http1);
        kestrel.ListenAnyIP(5001, listen => listen.Protocols = HttpProtocols.Http2);
    });
}

builder.Services.AddGrpc();
builder.Services.AddSingleton<ModelService>();
builder.Services.AddSingleton<ConflictAwarenessService>();
builder.Services.AddSingleton<OperationHub>();
builder.Services.AddSingleton<LiveRunService>();
// A request body that cannot be read (a number with decimals where a whole number belongs, …) is
// reported with its reason instead of a bare "400 Bad Request"; see the handler below.
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

var app = builder.Build();

app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (!context.Response.HasStarted)
    {
        var reason = ex.InnerException is System.Text.Json.JsonException json
            ? $"The request could not be read: {json.Message}"
            : $"The request could not be read: {ex.Message}";
        context.Response.StatusCode = ex.StatusCode;
        await context.Response.WriteAsJsonAsync(new { error = reason });
    }
});

// Instantiate the hub eagerly so it observes operations from the start.
_ = app.Services.GetRequiredService<OperationHub>();

// The web frontend is a static single-page app in wwwroot (no build step);
// it talks to the JSON APIs mapped below.
// It is located explicitly so the server also works when started from another
// directory (e.g. `dotnet path/to/ModelSync.Server.dll`): prefer the content
// root, otherwise walk up from the binaries to the project's wwwroot.
var webRoot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
     !File.Exists(Path.Combine(webRoot, "index.html")) && directory is not null;
     directory = directory.Parent)
{
    webRoot = Path.Combine(directory.FullName, "wwwroot");
}

if (File.Exists(Path.Combine(webRoot, "index.html")))
{
    var files = new PhysicalFileProvider(webRoot);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = files });

    // Browsers also ask for /favicon.ico on their own and keep an icon cached per origin
    // (another application on the same port leaves its icon behind). Answer with the mark.
    app.MapGet("/favicon.ico", () => Results.File(Path.Combine(webRoot, "favicon.svg"), "image/svg+xml"));
}

app.MapGrpcService<ModelSyncGrpcService>();
app.MapDashboard();
app.MapEditor();
app.MapResearch();
app.MapExploration();
app.MapLive();

// Optional demo scenarios so a fresh server shows meaningful content.
// Opt-in only and seeded through the regular checkout/apply/commit API so
// branch heads stay consistent:
//   --seed-demo        the research scenario (Car Power Window, alice vs. bob)
//   --seed-components  the original small component scenario
var seed = Environment.GetEnvironmentVariable("MODELSYNC_SEED_DEMO");
if (args.Contains("--seed-components") || seed == "components")
{
    DemoDataSeeder.Seed(app.Services.GetRequiredService<ModelService>());
}
else if (args.Contains("--seed-demo") || seed is "1" or "true")
{
    DemoDataSeeder.SeedCarWindow(app.Services.GetRequiredService<ModelService>());
}

app.Run();

// Exposed for in-process end-to-end tests (WebApplicationFactory).
public partial class Program;
