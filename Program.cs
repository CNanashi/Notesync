/*
 * NoteSync — Bloc-notes collaboratif temps réel
 * C# / .NET 10 — aucune dépendance NuGet
 *
 * Variables d'environnement (Railway) :
 *   ADMIN_KEY        clé secrète admin  (ex: monMotDePasse123)
 *   DISCORD_WEBHOOK  URL webhook Discord pour les notifs (optionnel)
 *
 * Endpoints admin :
 *   GET  /admin/users                    → qui est connecté (public)
 *   GET  /admin/bans?key=X               → liste des bannis
 *   POST /admin/ban?user=Bob&key=X       → bannir + kick Bob
 *   POST /admin/unban?user=Bob&key=X     → débannir Bob
 *   POST /admin/clear?key=X             → vider le texte
 *
 * Lancer  : dotnet run
 * Ouvrir  : http://localhost:3000
 */

using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

// ── Config ────────────────────────────────────────────────────────────────────
var ADMIN_KEY       = Environment.GetEnvironmentVariable("ADMIN_KEY")       ?? "admin";
var DISCORD_WEBHOOK = Environment.GetEnvironmentVariable("DISCORD_WEBHOOK") ?? "";
const string BAN_FILE = "banned.json";

// ── État ──────────────────────────────────────────────────────────────────────
var sharedText  = string.Empty;
var textLock    = new object();
var sseClients  = new ConcurrentDictionary<HttpListenerResponse, string>();
var bannedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

// Chargement des bans depuis disque
if (File.Exists(BAN_FILE))
{
    try
    {
        var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(BAN_FILE));
        if (list != null) foreach (var u in list) bannedUsers.Add(u);
        Console.WriteLine($"  [Ban] {bannedUsers.Count} utilisateur(s) banni(s) chargé(s).");
    }
    catch { }
}

void SaveBans() => File.WriteAllText(BAN_FILE, JsonSerializer.Serialize(bannedUsers.ToList()));

// ── Discord webhook ───────────────────────────────────────────────────────────
async Task DiscordNotify(string message, int color = 0x5b6ef5)
{
    if (string.IsNullOrEmpty(DISCORD_WEBHOOK)) return;
    try
    {
        using var http = new HttpClient();
        var payload = JsonSerializer.Serialize(new { embeds = new[] { new { description = message, color } } });
        await http.PostAsync(DISCORD_WEBHOOK, new StringContent(payload, Encoding.UTF8, "application/json"));
    }
    catch { }
}

// ── SSE ───────────────────────────────────────────────────────────────────────
void Broadcast(string newText, HttpListenerResponse? except = null)
{
    lock (textLock) sharedText = newText;
    var users   = sseClients.Values.Distinct().OrderBy(x => x).ToList();
    var data    = Encoding.UTF8.GetBytes($"data:{JsonSerializer.Serialize(new { text = newText, users })}\n\n");
    foreach (var (resp, _) in sseClients)
    {
        if (resp == except) continue;
        try { resp.OutputStream.Write(data); resp.OutputStream.Flush(); } catch { }
    }
}

void BroadcastUsers()
{
    var users = sseClients.Values.Distinct().OrderBy(x => x).ToList();
    var data  = Encoding.UTF8.GetBytes($"data:{JsonSerializer.Serialize(new { users })}\n\n");
    foreach (var (resp, _) in sseClients)
        try { resp.OutputStream.Write(data); resp.OutputStream.Flush(); } catch { }
}

void KickUser(string name)
{
    var data = Encoding.UTF8.GetBytes(
        $"data:{JsonSerializer.Serialize(new { kicked = true, reason = "Tu as été banni par l'administrateur." })}\n\n");
    foreach (var (resp, uname) in sseClients)
    {
        if (!uname.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
        try { resp.OutputStream.Write(data); resp.OutputStream.Flush(); } catch { }
    }
}

// ── IP locale ─────────────────────────────────────────────────────────────────
static string GetLocalIP()
{
    foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
    {
        if (ni.OperationalStatus != OperationalStatus.Up) continue;
        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
        foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                return ua.Address.ToString();
    }
    return "localhost";
}

// ── HTML ──────────────────────────────────────────────────────────────────────
const string HTML = """
<!DOCTYPE html>
<html lang="fr">
<head>
<meta charset="UTF-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>NoteSync</title>
<link href="https://fonts.googleapis.com/css2?family=DM+Mono:wght@400;500&family=DM+Sans:wght@400;500;600&display=swap" rel="stylesheet">
<style>
:root {
  --bg:#0c0e14;--surface:#12151e;--border:#1e2133;
  --accent:#5b6ef5;--accent2:#8b9cf7;
  --text:#c8cde8;--muted:#4a5070;
  --success:#3dd68c;--danger:#f26c6c;
}
*{box-sizing:border-box;margin:0;padding:0}
html,body{height:100%;background:var(--bg);color:var(--text);font-family:'DM Sans',sans-serif}
body{display:flex;flex-direction:column;height:100vh;overflow:hidden}
header{display:flex;align-items:center;gap:12px;padding:0 20px;height:48px;background:var(--surface);border-bottom:1px solid var(--border);flex-shrink:0}
.logo{font-family:'DM Mono',monospace;font-size:14px;font-weight:500;color:var(--accent2);letter-spacing:.04em}
.logo span{color:var(--muted)}
.sep{width:1px;height:20px;background:var(--border)}
.pill{display:flex;align-items:center;gap:6px;padding:3px 10px;border-radius:999px;font-size:12px;font-weight:500;background:color-mix(in srgb,var(--success) 12%,transparent);color:var(--success)}
.pill-dot{width:6px;height:6px;border-radius:50%;background:var(--success);animation:blink 2s ease-in-out infinite}
@keyframes blink{0%,100%{opacity:1}50%{opacity:.3}}
.pill.off{background:color-mix(in srgb,var(--danger) 12%,transparent);color:var(--danger)}
.pill.off .pill-dot{background:var(--danger)}
.spacer{flex:1}
#save-btn{background:var(--accent);color:#fff;border:none;padding:6px 16px;border-radius:6px;font-family:'DM Sans',sans-serif;font-size:13px;font-weight:600;cursor:pointer;transition:opacity .15s}
#save-btn:hover{opacity:.85}
#users-bar{display:flex;align-items:center;gap:8px;padding:0 20px;height:38px;background:var(--bg);border-bottom:1px solid var(--border);flex-shrink:0;overflow-x:auto}
.chip{font-size:11px;font-weight:600;letter-spacing:.04em;padding:2px 10px;border-radius:999px;white-space:nowrap;opacity:0;animation:fi .3s ease forwards}
@keyframes fi{to{opacity:1}}
#users-label{font-size:11px;color:var(--muted);white-space:nowrap}
#editor{flex:1;width:100%;resize:none;background:var(--bg);color:var(--text);border:none;outline:none;padding:28px 32px;font-family:'DM Mono',monospace;font-size:14px;line-height:1.8;caret-color:var(--accent2)}
#editor::placeholder{color:var(--muted);font-style:italic}
footer{display:flex;align-items:center;gap:20px;padding:0 20px;height:30px;background:var(--surface);border-top:1px solid var(--border);flex-shrink:0;font-size:11px;color:var(--muted);font-family:'DM Mono',monospace}
footer b{color:var(--accent2)}
#overlay{position:fixed;inset:0;z-index:50;background:rgba(12,14,20,.85);backdrop-filter:blur(8px);display:flex;align-items:center;justify-content:center}
.modal{background:var(--surface);border:1px solid var(--border);border-radius:16px;padding:40px 36px;width:360px;box-shadow:0 32px 80px rgba(0,0,0,.6)}
.modal-logo{font-family:'DM Mono',monospace;font-size:22px;font-weight:500;color:var(--accent2);margin-bottom:6px}
.modal p{font-size:13px;color:var(--muted);margin-bottom:28px;line-height:1.6}
.fl{font-size:11px;font-weight:600;letter-spacing:.08em;color:var(--muted);text-transform:uppercase;margin-bottom:8px}
#name-input{width:100%;background:var(--bg);border:1px solid var(--border);border-radius:8px;color:var(--text);padding:11px 14px;font-family:'DM Mono',monospace;font-size:14px;outline:none;margin-bottom:16px;transition:border-color .15s}
#name-input:focus{border-color:var(--accent)}
#join-btn{width:100%;background:var(--accent);color:#fff;border:none;padding:12px;border-radius:8px;font-family:'DM Sans',sans-serif;font-size:14px;font-weight:600;cursor:pointer;transition:opacity .15s}
#join-btn:hover{opacity:.88}
#ban-screen{position:fixed;inset:0;background:rgba(12,14,20,.97);display:none;flex-direction:column;align-items:center;justify-content:center;z-index:100}
.ban-box{background:color-mix(in srgb,var(--danger) 10%,var(--surface));border:1px solid var(--danger);border-radius:16px;padding:48px;text-align:center;max-width:380px}
.ban-box h2{color:var(--danger);font-size:22px;margin-bottom:14px}
.ban-box p{color:var(--muted);font-size:14px;line-height:1.7}
</style>
</head>
<body>

<div id="ban-screen">
  <div class="ban-box">
    <h2>🚫 Accès refusé</h2>
    <p id="ban-reason">Tu as été banni par l'administrateur.</p>
  </div>
</div>

<div id="overlay">
  <div class="modal">
    <div class="modal-logo">note<span style="color:var(--accent)">sync</span></div>
    <p>Bloc-notes collaboratif en temps réel.<br>Choisis un nom pour rejoindre.</p>
    <div class="fl">Ton nom</div>
    <input id="name-input" type="text" placeholder="Ex : Alice" maxlength="20" autofocus autocomplete="off">
    <button id="join-btn">Rejoindre →</button>
  </div>
</div>

<header>
  <div class="logo">note<span>sync</span></div>
  <div class="sep"></div>
  <div class="pill" id="pill"><div class="pill-dot"></div><span id="pill-txt">Connecté</span></div>
  <div class="spacer"></div>
  <button id="save-btn">↓ Sauvegarder</button>
</header>
<div id="users-bar"><span id="users-label">En ligne :</span><div id="users"></div></div>
<textarea id="editor" placeholder="Commence à écrire…&#10;Tout le monde voit les changements en temps réel."></textarea>
<footer><span><b>Ctrl+S</b> sauvegarder</span><span><b id="cc">0</b> car.</span><span><b id="lc">1</b> lignes</span></footer>

<script>
const PAL=[['#5b6ef5','#1a1e40'],['#3dd68c','#0d2b1e'],['#f5a623','#2e200a'],
           ['#f26c6c','#2e1111'],['#a78bfa','#1e1535'],['#22d3ee','#0a2228']];
const uc={};let ci=0;
function cf(n){if(!uc[n]){const[fg,bg]=PAL[ci++%PAL.length];uc[n]={fg,bg}}return uc[n]}

let name='',es=null,skip=false,t=null;
const ed=document.getElementById('editor');

function join(){
  const n=document.getElementById('name-input').value.trim();
  if(!n)return;
  name=n;
  document.getElementById('overlay').style.display='none';
  ed.focus();connect();
}
document.getElementById('join-btn').onclick=join;
document.getElementById('name-input').onkeydown=e=>{if(e.key==='Enter')join()};

function connect(){
  es=new EventSource('/events?name='+encodeURIComponent(name));
  es.onmessage=e=>{
    const m=JSON.parse(e.data);
    if(m.kicked){
      es.close();ed.disabled=true;
      document.getElementById('ban-reason').textContent=m.reason||'Accès refusé.';
      document.getElementById('ban-screen').style.display='flex';
      return;
    }
    if(m.text!==undefined&&!skip){
      const s=ed.selectionStart;ed.value=m.text;ed.selectionStart=ed.selectionEnd=s;cnt();
    }
    skip=false;
    if(m.users)ru(m.users);
  };
  es.onopen=()=>st(true);
  es.onerror=()=>{st(false);es.close();setTimeout(connect,2000)};
}

function st(ok){
  document.getElementById('pill').className='pill'+(ok?'':' off');
  document.getElementById('pill-txt').textContent=ok?'Connecté':'Reconnexion…';
}
function ru(users){
  document.getElementById('users').innerHTML=users.map(u=>{
    const{fg,bg}=cf(u);
    return`<span class="chip" style="background:${bg};color:${fg}">${u}</span>`;
  }).join('');
}

ed.oninput=()=>{
  cnt();clearTimeout(t);
  t=setTimeout(()=>{skip=true;fetch('/update',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({text:ed.value,from:name})})},25);
};

function cnt(){
  document.getElementById('cc').textContent=ed.value.length;
  document.getElementById('lc').textContent=ed.value.split('\n').length;
}

function save(){
  const a=document.createElement('a');
  a.href=URL.createObjectURL(new Blob([ed.value],{type:'text/plain'}));
  a.download='notes.txt';a.click();
}
document.getElementById('save-btn').onclick=save;
document.addEventListener('keydown',e=>{if((e.ctrlKey||e.metaKey)&&e.key==='s'){e.preventDefault();save()}});
</script>
</body>
</html>
""";

// ── Démarrage serveur ─────────────────────────────────────────────────────────
int PORT = int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var ep) ? ep : 3000;

HttpListener listener;
try { listener = new HttpListener(); listener.Prefixes.Add($"http://+:{PORT}/"); listener.Start(); }
catch (HttpListenerException)
{ listener = new HttpListener(); listener.Prefixes.Add($"http://localhost:{PORT}/"); listener.Start(); }

var localIP  = GetLocalIP();
bool isCloud = Environment.GetEnvironmentVariable("RAILWAY_PUBLIC_DOMAIN") != null;
string pub   = Environment.GetEnvironmentVariable("RAILWAY_PUBLIC_DOMAIN") is { } rpd
    ? $"https://{rpd}" : $"http://{localIP}:{PORT}";

Console.ForegroundColor = ConsoleColor.Cyan;
Console.WriteLine("\n  ╔══════════════════════════════════════════════╗");
Console.WriteLine("  ║       NoteSync — Bloc-notes collaboratif     ║");
Console.WriteLine("  ╠══════════════════════════════════════════════╣");
Console.ResetColor();
Console.WriteLine(isCloud
    ? $"  ║  URL      →  {pub}".PadRight(47) + "║"
    : $"  ║  Local    →  http://localhost:{PORT}".PadRight(47) + "║\n" +
      $"  ║  Invités  →  {pub}".PadRight(47) + "║");
Console.ForegroundColor = ConsoleColor.Cyan;
Console.WriteLine("  ╠══════════════════════════════════════════════╣");
Console.WriteLine($"  ║  Admin key  : {ADMIN_KEY}".PadRight(47) + "║");
Console.WriteLine($"  ║  Ban  : POST {pub}/admin/ban?user=X&key=Y".PadRight(47)[..47] + "  ║");
Console.WriteLine("  ╚══════════════════════════════════════════════╝\n");
Console.ResetColor();

await DiscordNotify($"🟢 **NoteSync démarré** — [{pub}]({pub})", 0x3dd68c);

// ── Boucle requêtes ───────────────────────────────────────────────────────────
while (true)
{
    HttpListenerContext ctx;
    try { ctx = await listener.GetContextAsync(); } catch { break; }

    _ = Task.Run(async () =>
    {
        var req  = ctx.Request;
        var resp = ctx.Response;
        var path = req.Url?.AbsolutePath ?? "/";

        try
        {
            // ── Page HTML ─────────────────────────────────────────────────────
            if (req.HttpMethod == "GET" && path == "/")
            {
                var b = Encoding.UTF8.GetBytes(HTML);
                resp.ContentType = "text/html; charset=utf-8";
                resp.ContentLength64 = b.Length;
                await resp.OutputStream.WriteAsync(b);
                resp.Close(); return;
            }

            // ── SSE /events ───────────────────────────────────────────────────
            if (req.HttpMethod == "GET" && path == "/events")
            {
                var name = req.QueryString["name"] ?? "Anonyme";

                resp.ContentType = "text/event-stream";
                resp.Headers.Add("Cache-Control", "no-cache");
                resp.Headers.Add("Access-Control-Allow-Origin", "*");
                resp.SendChunked = true;

                // Banni → kick immédiat
                if (bannedUsers.Contains(name))
                {
                    var kick = Encoding.UTF8.GetBytes(
                        $"data:{JsonSerializer.Serialize(new { kicked = true, reason = "Tu es banni de cette session." })}\n\n");
                    await resp.OutputStream.WriteAsync(kick);
                    await resp.OutputStream.FlushAsync();
                    resp.Close(); return;
                }

                sseClients.TryAdd(resp, name);
                Console.WriteLine($"  [+] {name} connecté ({sseClients.Count} en ligne)");
                await DiscordNotify($"👤 **{name}** a rejoint la session. ({sseClients.Count} en ligne)");

                string cur; lock (textLock) cur = sharedText;
                var users = sseClients.Values.Distinct().OrderBy(x => x).ToList();
                var init  = Encoding.UTF8.GetBytes($"data:{JsonSerializer.Serialize(new { text = cur, users })}\n\n");
                await resp.OutputStream.WriteAsync(init);
                await resp.OutputStream.FlushAsync();
                BroadcastUsers();

                using var cts = new CancellationTokenSource();
                try
                {
                    while (true)
                    {
                        await Task.Delay(15_000, cts.Token);
                        var hb = Encoding.UTF8.GetBytes(": hb\n\n");
                        await resp.OutputStream.WriteAsync(hb, cts.Token);
                        await resp.OutputStream.FlushAsync(cts.Token);
                    }
                }
                catch
                {
                    sseClients.TryRemove(resp, out _);
                    Console.WriteLine($"  [-] {name} déconnecté ({sseClients.Count} en ligne)");
                    BroadcastUsers();
                }
                return;
            }

            // ── POST /update ──────────────────────────────────────────────────
            if (req.HttpMethod == "POST" && path == "/update")
            {
                using var sr = new StreamReader(req.InputStream, Encoding.UTF8);
                var body = await sr.ReadToEndAsync();
                using var doc = JsonDocument.Parse(body);
                var newText = doc.RootElement.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
                Broadcast(newText, resp);
                resp.StatusCode = 204; resp.Close(); return;
            }

            // ── GET /admin/users (public) ─────────────────────────────────────
            if (req.HttpMethod == "GET" && path == "/admin/users")
            {
                var list = sseClients.Values.Distinct().OrderBy(x => x).ToList();
                var b = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { count = list.Count, users = list }));
                resp.ContentType = "application/json"; resp.ContentLength64 = b.Length;
                await resp.OutputStream.WriteAsync(b); resp.Close(); return;
            }

            // ── Endpoints admin protégés ──────────────────────────────────────
            if (path.StartsWith("/admin/"))
            {
                var key = req.QueryString["key"] ?? "";
                if (!key.Equals(ADMIN_KEY, StringComparison.Ordinal))
                {
                    resp.StatusCode = 403;
                    var b = Encoding.UTF8.GetBytes("{\"error\":\"Cle incorrecte\"}");
                    resp.ContentType = "application/json"; resp.ContentLength64 = b.Length;
                    await resp.OutputStream.WriteAsync(b); resp.Close(); return;
                }

                // GET /admin/bans
                if (req.HttpMethod == "GET" && path == "/admin/bans")
                {
                    var b = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { banned = bannedUsers.ToList() }));
                    resp.ContentType = "application/json"; resp.ContentLength64 = b.Length;
                    await resp.OutputStream.WriteAsync(b); resp.Close(); return;
                }

                var user = req.QueryString["user"] ?? "";

                // POST /admin/ban
                if (req.HttpMethod == "POST" && path == "/admin/ban" && !string.IsNullOrEmpty(user))
                {
                    bannedUsers.Add(user); SaveBans();
                    KickUser(user); BroadcastUsers();
                    Console.WriteLine($"  [BAN] {user}");
                    await DiscordNotify($"🔨 **{user}** banni de la session.", 0xf26c6c);
                    var b = Encoding.UTF8.GetBytes($"{{\"ok\":true,\"banned\":\"{user}\"}}");
                    resp.ContentType = "application/json"; resp.ContentLength64 = b.Length;
                    await resp.OutputStream.WriteAsync(b); resp.Close(); return;
                }

                // POST /admin/unban
                if (req.HttpMethod == "POST" && path == "/admin/unban" && !string.IsNullOrEmpty(user))
                {
                    bannedUsers.Remove(user); SaveBans();
                    Console.WriteLine($"  [UNBAN] {user}");
                    await DiscordNotify($"✅ **{user}** débanni.", 0x3dd68c);
                    var b = Encoding.UTF8.GetBytes($"{{\"ok\":true,\"unbanned\":\"{user}\"}}");
                    resp.ContentType = "application/json"; resp.ContentLength64 = b.Length;
                    await resp.OutputStream.WriteAsync(b); resp.Close(); return;
                }

                // POST /admin/clear
                if (req.HttpMethod == "POST" && path == "/admin/clear")
                {
                    Broadcast(""); Console.WriteLine("  [ADMIN] Texte vidé.");
                    var b = Encoding.UTF8.GetBytes("{\"ok\":true}");
                    resp.ContentType = "application/json"; resp.ContentLength64 = b.Length;
                    await resp.OutputStream.WriteAsync(b); resp.Close(); return;
                }
            }

            resp.StatusCode = 404; resp.Close();
        }
        catch { try { resp.Abort(); } catch { } }
    });
}
