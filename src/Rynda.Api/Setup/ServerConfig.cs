using System.Runtime.Versioning;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Rynda.Api.Setup;

/* Настройки сервера одним файлом /etc/rynda/server.json: те же имена, что у переменных окружения, ключи через двоеточие.
   Мастер меняет только свои, дописанное человеком сохраняется. Внутри пароль базы, поэтому файл читают root и служба */
[UnsupportedOSPlatform("windows")]
public sealed class ServerConfig
{
    public const string Path = "/etc/rynda/server.json", Draft = Path + ".draft";
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    readonly JsonObject root;
    ServerConfig(JsonObject root) => this.root = root;

    public static bool Exists => File.Exists(Path);

    public static ServerConfig Load() => Read(Path);
    /* Для мастера: рабочие настройки, а до первого запуска - то, на чём его прервали */
    public static ServerConfig LoadDraft() => Read(Exists ? Path : Draft);

    static ServerConfig Read(string path)
    {
        if (!File.Exists(path)) return new([]);
        try
        {
            return new(JsonNode.Parse(File.ReadAllText(path), documentOptions: new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                ?? throw new SetupStopped(Tr($"В {path} ожидались настройки в фигурных скобках.")));
        }
        catch (JsonException e) { throw new SetupStopped(Tr($"Файл {path} не читается: {e.Message} Исправьте его или уберите, и запустите мастер снова.")); }
    }

    public static ServerConfig Parse(string json) => new((JsonObject)JsonNode.Parse(json)!);
    public override string ToString() => root.ToJsonString(Json) + "\n";

    public string? this[string key]
    {
        get
        {
            JsonNode? node = root;
            foreach (var part in key.Split(':')) node = (node as JsonObject)?[part];
            return node is JsonValue v ? v.ToString() : null;
        }
        set
        {
            var (at, parts) = (root, key.Split(':'));
            foreach (var part in parts[..^1])
            {
                if (at[part] is not JsonObject next)
                {
                    if (value is null) return;
                    at[part] = next = [];
                }
                at = next;
            }
            if (value is null) at.Remove(parts[^1]);
            else at[parts[^1]] = value;
        }
    }

    public Task SaveAsync(Machine machine, string path) => machine.WriteAsync(path, ToString(), "root:rynda", "640");

    // ---------- то, что спрашивает мастер ----------

    public string? Language { get => this["Language"]; set => this["Language"] = value; }
    /* Как приложение доходит до сервера: "rynda.example.org" или "192.168.1.5:8790" */
    public string? Address { get => this["Setup:Address"]; set => this["Setup:Address"] = value; }
    /* Prometheus, Alertmanager и node_exporter ставил мастер - он же может переписывать их настройки; чужие не трогает */
    public bool OwnPrometheus { get => Is("Setup:OwnPrometheus"); set => Is("Setup:OwnPrometheus", value); }
    public bool OwnAlertmanager { get => Is("Setup:OwnAlertmanager"); set => Is("Setup:OwnAlertmanager", value); }
    public bool OwnNode { get => Is("Setup:OwnNode"); set => Is("Setup:OwnNode", value); }
    bool Is(string key) => this[key] == "true";
    void Is(string key, bool value) => this[key] = value ? "true" : null;
    public bool OwnCertificate => this["Kestrel:Endpoints:Own:Url"] is not null;
}
