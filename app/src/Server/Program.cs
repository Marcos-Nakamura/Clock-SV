using System.Text.Json;
using System.Text.Json.Serialization;
using ServidorClock.Core;
using ServidorClock.Server;

var config = ServerConfig.Parse(args, out var configError);
if (config == null)
{
    Console.Error.WriteLine(configError);
    Console.Error.WriteLine();
    Console.Error.WriteLine(ServerConfig.Usage);
    return 2;
}

try { PathRules.EnsureSeparate(config.ShareRoot, config.DataRoot); }
catch (RuleException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}

Directory.CreateDirectory(config.ShareRoot);
Directory.CreateDirectory(config.DataRoot);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.WebHost.UseUrls($"http://127.0.0.1:{config.Port}"); // somente este PC; o painel não é aberto para a rede
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});

IClock clock = new SystemClock();
var users = new UserRepository(Path.Combine(config.DataRoot, "users.json"));
var history = new HistoryLog(Path.Combine(config.DataRoot, "history.jsonl"), clock);
var versions = new VersionStore(config.DataRoot, clock);
var sync = new ShareSynchronizer(config.ShareRoot, config.DataRoot, versions, history, clock);
var service = new AdminService(users, history, versions, sync, clock);

builder.Services.AddSingleton(clock);
builder.Services.AddSingleton(config);
builder.Services.AddSingleton(sync);
builder.Services.AddSingleton(service);
builder.Services.AddSingleton(versions);
builder.Services.AddSingleton(new SessionStore(clock));
builder.Services.AddSingleton<SyncStatus>();
builder.Services.AddSingleton<SyncWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncWorker>());

var app = builder.Build();
var allowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{
    $"127.0.0.1:{config.Port}", $"localhost:{config.Port}",
};
const string CookieName = "sc_sessao";

// --- Proteções gerais ---
app.Use(async (ctx, next) =>
{
    // Só aceita o painel aberto pelo endereço local (protege contra páginas de fora que tentem falar com o painel).
    if (!allowedHosts.Contains(ctx.Request.Host.Value ?? ""))
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    var h = ctx.Response.Headers;
    h["Content-Security-Policy"] = "default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    if (ctx.Request.Path.StartsWithSegments("/api")) h["Cache-Control"] = "no-store";
    await next();
});

// --- Erros viram respostas claras em português ---
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (ForbiddenException ex) { await Fail(ctx, StatusCodes.Status403Forbidden, ex.Message); }
    catch (RuleException ex) { await Fail(ctx, StatusCodes.Status400BadRequest, ex.Message); }
    catch (BadHttpRequestException) { await Fail(ctx, StatusCodes.Status400BadRequest, "Pedido inválido."); }
    catch (JsonException) { await Fail(ctx, StatusCodes.Status400BadRequest, "Pedido inválido."); }
    catch (IOException ex)
    {
        app.Logger.LogError(ex, "Erro de arquivo");
        await Fail(ctx, StatusCodes.Status500InternalServerError, "Erro ao acessar os arquivos do servidor. Veja o histórico para detalhes.");
    }
});

// --- Login obrigatório e proteção contra pedidos forjados ---
var openPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "/api/setup-needed", "/api/setup", "/api/login" };
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? "";
    if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) { await next(); return; }

    var isRead = HttpMethods.IsGet(ctx.Request.Method);
    if (!isRead && ctx.Request.Headers["X-Painel"] != "1")
    {
        await Fail(ctx, StatusCodes.Status400BadRequest, "Pedido inválido.");
        return;
    }
    if (openPaths.Contains(path)) { await next(); return; }

    var sessions = ctx.RequestServices.GetRequiredService<SessionStore>();
    var user = sessions.Validate(ctx.Request.Cookies[CookieName]);
    if (user == null || !service.IsAdmin(user))
    {
        await Fail(ctx, StatusCodes.Status401Unauthorized, "Entre com sua conta de administrador.");
        return;
    }
    ctx.Items["user"] = user;
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

static string Who(HttpContext ctx) => (string)ctx.Items["user"]!;
static async Task Fail(HttpContext ctx, int status, string message)
{
    if (ctx.Response.HasStarted) return;
    ctx.Response.StatusCode = status;
    await ctx.Response.WriteAsJsonAsync(new { error = message });
}

// ---------- Primeiro acesso e sessão ----------
app.MapGet("/api/setup-needed", () => Results.Ok(new { needed = service.NeedsSetup }));

app.MapPost("/api/setup", (Credentials body) =>
{
    service.CreateFirstAdmin(body.Name, body.Password);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/login", (Credentials body, HttpContext ctx, SessionStore sessions) =>
{
    var result = service.Login(body.Name, body.Password);
    if (!result.Ok) return Results.Json(new { error = result.Message }, statusCode: StatusCodes.Status401Unauthorized);
    if (!service.IsAdmin(result.UserName!))
        return Results.Json(new { error = "Este painel é só para o administrador." }, statusCode: StatusCodes.Status403Forbidden);
    var token = sessions.Create(result.UserName!);
    ctx.Response.Cookies.Append(CookieName, token, new CookieOptions
    {
        HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true,
    });
    return Results.Ok(new { name = result.UserName });
});

app.MapPost("/api/logout", (HttpContext ctx, SessionStore sessions) =>
{
    sessions.Remove(ctx.Request.Cookies[CookieName]);
    ctx.Response.Cookies.Delete(CookieName);
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/me", (HttpContext ctx) => Results.Ok(new { name = Who(ctx) }));

// ---------- Estado do servidor ----------
app.MapGet("/api/status", (SyncStatus status) =>
{
    long? free = null;
    try { free = new DriveInfo(Path.GetPathRoot(config.ShareRoot)!).AvailableFreeSpace; } catch (Exception) { }
    return Results.Ok(new
    {
        share = config.ShareRoot,
        data = config.DataRoot,
        liveFiles = sync.LiveCount,
        trashItems = versions.ListTrash().Count,
        retentionDays = VersionStore.RetentionDays,
        freeBytes = free,
        lastRunUtc = status.LastRunUtc,
        lastResult = status.LastResult,
        lastError = status.LastError,
    });
});

app.MapPost("/api/sync", async (SyncWorker worker) =>
{
    await worker.RunOnce();
    return Results.Ok(new { ok = true });
});

// ---------- Usuários ----------
app.MapGet("/api/users", (HttpContext ctx) => Results.Ok(service.ListUsers(Who(ctx))));

app.MapPost("/api/users", (NewUser body, HttpContext ctx) =>
{
    service.AddUser(Who(ctx), body.Name, body.Password, body.IsAdmin);
    return Results.Ok(new { ok = true });
});

app.MapDelete("/api/users/{name}", (string name, HttpContext ctx) =>
{
    service.RemoveUser(Who(ctx), name);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/users/{name}/enabled", (string name, FlagBody body, HttpContext ctx) =>
{
    service.SetEnabled(Who(ctx), name, body.Value);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/users/{name}/password", (string name, PasswordBody body, HttpContext ctx) =>
{
    service.SetPassword(Who(ctx), name, body.Password);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/users/{name}/remote", (string name, FlagBody body, HttpContext ctx) =>
{
    service.SetRemoteAccess(Who(ctx), name, body.Value);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/users/{name}/folders", (string name, FolderBody body, HttpContext ctx) =>
{
    service.SetFolder(Who(ctx), name, body.Folder, body.Level);
    return Results.Ok(new { ok = true });
});

// ---------- Histórico ----------
app.MapGet("/api/history", (HttpContext ctx, string? user, string? action, string? path, DateTime? from, DateTime? to, int? limit) =>
{
    HistoryAction? parsed = null;
    if (!string.IsNullOrWhiteSpace(action))
    {
        if (!Enum.TryParse<HistoryAction>(action, out var a)) throw new RuleException("Ação desconhecida.");
        parsed = a;
    }
    var filter = new HistoryFilter
    {
        User = user, Action = parsed, PathContains = path,
        FromUtc = from?.ToUniversalTime(), ToUtc = to?.ToUniversalTime(),
        Limit = Math.Clamp(limit ?? 300, 1, 2000),
    };
    return Results.Ok(service.ListHistory(Who(ctx), filter));
});

// ---------- Lixeira e versões ----------
app.MapGet("/api/trash", (HttpContext ctx) =>
{
    var items = service.ListTrash(Who(ctx)).Select(t =>
    {
        var v = versions.GetVersion(t.LastVersionId);
        return new
        {
            t.Id, t.Path, t.DeletedUtc, t.DeletedBy,
            expiresUtc = t.DeletedUtc.AddDays(VersionStore.RetentionDays),
            length = v?.Length ?? 0,
        };
    });
    return Results.Ok(items);
});

app.MapPost("/api/trash/{id}/restore", (string id, HttpContext ctx) =>
    Results.Ok(new { path = service.RestoreFromTrash(Who(ctx), id) }));

app.MapPost("/api/trash/empty", (HttpContext ctx) => Results.Ok(service.EmptyTrash(Who(ctx))));

app.MapGet("/api/versions", (HttpContext ctx, string path) => Results.Ok(service.ListVersions(Who(ctx), path)));

app.MapPost("/api/versions/{id}/restore", (string id, HttpContext ctx) =>
    Results.Ok(new { path = service.RestoreVersion(Who(ctx), id) }));

app.MapDelete("/api/versions/{id}", (string id, HttpContext ctx) =>
{
    service.PurgeVersion(Who(ctx), id);
    return Results.Ok(new { ok = true });
});

Console.WriteLine($"Servidor de Arquivos — protótipo");
Console.WriteLine($"  Pasta compartilhada: {config.ShareRoot}");
Console.WriteLine($"  Dados internos:      {config.DataRoot}");
Console.WriteLine($"  Painel:              http://127.0.0.1:{config.Port}   (somente neste PC)");
Console.WriteLine("  Para encerrar: Ctrl+C");

app.Run();
return 0;

public sealed record Credentials(string Name, string Password);
public sealed record NewUser(string Name, string Password, bool IsAdmin);
public sealed record FlagBody(bool Value);
public sealed record PasswordBody(string Password);
public sealed record FolderBody(string Folder, AccessLevel Level);
