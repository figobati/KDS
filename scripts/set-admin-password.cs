#:project ../src/Kds.Infrastructure/Kds.Infrastructure.csproj
#:property PublishAot=false

using System.Globalization;
using Kds.Core.Auth;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

// 本机运维脚本：给本机 SQLite 库里的账号写入初始 / 重置口令（PBKDF2 哈希直写 UserAccount）。
// 不进 HTTP 面（U1：不做未鉴权「首次设口令」端点）。
//
// 用法：
//   dotnet run scripts/set-admin-password.cs -- --db <kds.db 路径> --user admin --password <口令> [--store 123]
// 也可用环境变量 KDS_ADMIN_PASSWORD 或标准输入提供口令（避免口令进 shell 历史）。

var argsMap = ParseArgs(args);

if (!argsMap.TryGetValue("db", out var dbPath) || string.IsNullOrWhiteSpace(dbPath))
{
    Console.Error.WriteLine("用法：dotnet run scripts/set-admin-password.cs -- --db <kds.db> --user <账号> [--password <口令>] [--store <StoreId>]");
    Console.Error.WriteLine("缺少 --db <SQLite 库文件路径>。");
    return 1;
}

if (!argsMap.TryGetValue("user", out var userName) || string.IsNullOrWhiteSpace(userName))
{
    Console.Error.WriteLine("缺少 --user <账号名>。");
    return 1;
}

userName = userName.Trim();
if (userName.Length > 64)
{
    Console.Error.WriteLine("账号名过长（≤64）。");
    return 1;
}

string? password = null;
if (argsMap.TryGetValue("password", out var cliPassword))
{
    password = cliPassword;
}
else if (Environment.GetEnvironmentVariable("KDS_ADMIN_PASSWORD") is { Length: > 0 } envPassword)
{
    password = envPassword;
}
else if (Console.IsInputRedirected)
{
    password = Console.ReadLine();
}

if (string.IsNullOrEmpty(password))
{
    Console.Error.WriteLine("缺少口令：用 --password、环境变量 KDS_ADMIN_PASSWORD 或标准输入提供。");
    return 1;
}

if (password.Length > 128)
{
    Console.Error.WriteLine("口令过长（≤128）。");
    return 1;
}

var fullPath = Path.GetFullPath(dbPath);
if (!File.Exists(fullPath))
{
    Console.Error.WriteLine($"库文件不存在：{fullPath}");
    return 1;
}

var connectionString = new SqliteConnectionStringBuilder
{
    DataSource = fullPath,
    Pooling = false,
}.ToString();
var options = new DbContextOptionsBuilder<KdsDbContext>()
    .UseSqlite(connectionString)
    .Options;

await using var db = new KdsDbContext(options);

string? storeFilter = argsMap.TryGetValue("store", out var storeArg) && !string.IsNullOrWhiteSpace(storeArg)
    ? storeArg.Trim()
    : null;

var lowered = userName.ToLowerInvariant();
var matches = await db.UserAccounts
    .Where(x => !x.IsDeleted && x.UserName.ToLower() == lowered)
    .ToListAsync();
if (storeFilter is not null)
{
    matches = matches.Where(x => string.Equals(x.StoreId, storeFilter, StringComparison.Ordinal)).ToList();
}

if (matches.Count == 0)
{
    Console.Error.WriteLine($"未找到账号：{userName}（可用 --store 指定门店）。");
    return 1;
}

var account = matches.OrderBy(x => x.CreatedAt).First();
if (matches.Count > 1)
{
    Console.WriteLine($"提示：同名账号命中 {matches.Count} 条，取 CreatedAt 最早一条（StoreId={account.StoreId}）。");
}

var (hash, salt, iterations) = PasswordHasher.Hash(password);
var now = TruncateToSeconds(DateTimeOffset.Now);
account.PasswordHash = hash;
account.PasswordSalt = salt;
account.PasswordIterations = iterations;
account.PasswordUpdatedAt = now;
account.MustChangePassword = false;
account.FailedLoginCount = 0;
account.LockedUntil = null;
account.UpdatedAt = now;
account.UpdatedBy = "set-admin-password";
await db.SaveChangesAsync();

Console.WriteLine($"已更新账号 {account.UserName}（StoreId={account.StoreId}）的口令哈希（迭代 {iterations} 次）；未输出明文口令。");
return 0;

static Dictionary<string, string> ParseArgs(string[] raw)
{
    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var i = 0; i < raw.Length; i++)
    {
        var token = raw[i];
        if (!token.StartsWith("--", StringComparison.Ordinal))
        {
            continue;
        }

        var key = token[2..];
        if (i + 1 < raw.Length && !raw[i + 1].StartsWith("--", StringComparison.Ordinal))
        {
            map[key] = raw[++i];
        }
        else
        {
            map[key] = string.Empty;
        }
    }

    return map;
}

static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
    new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);
