// quizzler-web: Quizzler as a MyHub module (hub contract v1, see HubContract).
//
//   quizzler-web --port <port> [--db <path>] [--no-import] [--app-id <id>]
//
// --app-id: what /health reports as "app" (default "quizzler"). MyHub checks it equals the manifest's id, so the dev
// manifest (id "quizzler-dev") passes it.
//
// MyHub starts it with HUB_TOKEN set (see manifest.json). Run by hand without HUB_TOKEN, it makes a token and
// prints a link that hands it to the page; the token is never optional.
// The database is the tray app's (--db, else $QUIZZLER_DB, else %LOCALAPPDATA%\Quizzler\quizzler.db), so progress is shared.
using Quizzler.Data;
using Quizzler.Web;

const int DefaultPort = 47621;

int port = DefaultPort;
string? db = null;
var import = true;
var appId = HubContract.AppId;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p) && p is >= 1024 and <= 65535:
            port = p;
            i++;
            break;
        case "--db" when i + 1 < args.Length:
            db = args[++i];
            break;
        case "--no-import":
            import = false;
            break;
        case "--app-id" when i + 1 < args.Length && System.Text.RegularExpressions.Regex.IsMatch(args[i + 1], "^[a-z0-9][a-z0-9-]{0,39}$"):
            appId = args[++i];
            break;
        default:
            Console.Error.WriteLine($"Unknown or invalid argument: {args[i]}\nUsage: quizzler-web --port <1024-65535> [--db <path>] [--no-import] [--app-id <id>]");
            return 2;
    }
}

var given = Environment.GetEnvironmentVariable(HubContract.TokenEnv);
if (given is { Length: > 0 and < HubContract.MinTokenLength })
{
    Console.Error.WriteLine($"{HubContract.TokenEnv} must be at least {HubContract.MinTokenLength} characters.");
    return 2;
}
var token = string.IsNullOrEmpty(given) ? HubContract.NewToken() : given;

var options = new ServerOptions(
    port,
    db ?? Environment.GetEnvironmentVariable("QUIZZLER_DB") ?? QuizDatabase.DefaultPath,
    import ? Path.Combine(AppContext.BaseDirectory, "content") : null,
    token,
    HubContract.ParseOrigins(Environment.GetEnvironmentVariable(HubContract.OriginEnv)),
    appId);

var app = QuizzlerServer.Build(options);
Console.WriteLine($"Quizzler {QuizzlerServer.Version} on http://127.0.0.1:{port} (database {options.DbPath})");
if (string.IsNullOrEmpty(given))
{
    // The fragment (#...) is never sent to a server; the page reads the token from it once.
    Console.WriteLine($"Session token generated. Open:\n  http://127.0.0.1:{port}/#token={token}");
}
await app.RunAsync();
return 0;
