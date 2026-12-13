using System.Security.Cryptography;
using System.Text;
using PhasmoServer;
using PhasmoServer.Photon;
using PhasmoServer.Services;

var config = new ServerConfig();
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.WebHost.UseKestrelHttpsConfiguration();
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = 8 * 1024 * 1024;
    k.Limits.MaxConcurrentConnections = 512;
    k.ListenAnyIP(config.Port, l =>
    {
        l.UsePhoton(k.ApplicationServices.GetRequiredService<PhotonServer>());
        l.UseHttps(config.Certificate);
    });
});
builder.Services.AddSingleton(config);
builder.Services.AddSingleton<PhotonServer>();
builder.Services.AddSingleton<BadgeStore>();
builder.Services.AddSingleton<CloudCodeFiles>();

// One module per online service the game uses. To support another call, add or extend a module.
builder.Services.AddSingleton<IServiceModule, AuthModule>();
builder.Services.AddSingleton<IServiceModule, PlayerNamesModule>();
builder.Services.AddSingleton<IServiceModule, RemoteConfigModule>();
builder.Services.AddSingleton<IServiceModule, CloudCodeModule>();
builder.Services.AddSingleton<IServiceModule, LeaderboardsModule>();

var app = builder.Build();
var modules = app.Services.GetServices<IServiceModule>().ToDictionary(m => m.Host);
byte[] accessKey = Encoding.UTF8.GetBytes(config.AccessKey);

// The mod rewrites https://<host>/<path> to https://<this server>/<host>/<path>.
app.Map("/{host}/{**path}", async (HttpContext http, string host, string? path) =>
{
    byte[] given = Encoding.UTF8.GetBytes(http.Request.Headers["X-Private-Key"].ToString());
    if (!CryptographicOperations.FixedTimeEquals(given, accessKey)) return Results.StatusCode(403);

    var call = new ServiceCall(http, http.Request.Method, "/" + path);
    IResult? result = modules.TryGetValue(host, out var module) ? await module.Handle(call) : null;
    if (result != null)
    {
        app.Logger.LogInformation("{Method} {Host}{Path}", call.Method, host, call.Path);
        return result;
    }
    app.Logger.LogWarning("UNHANDLED {Method} {Host}{Path}", call.Method, host, call.Path);
    return Results.Json(new { title = "NOT_FOUND", detail = "Not available on this private server", status = 404, code = 54 }, statusCode: 404);
});

RemoteConfigModule.CreateFile();
app.Services.GetRequiredService<CloudCodeFiles>(); // copies the default answer files into the data folder
await app.StartAsync();
app.Logger.LogInformation("Join code: {JoinCode}", config.JoinCode);
app.Logger.LogInformation("Server ready");
await app.WaitForShutdownAsync();
