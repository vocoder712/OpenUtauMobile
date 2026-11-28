// 插件内置的引导声库设置页：宿主在插件详情里打开 WebView，页面由本机最小 HTTP 服务提供。
// 只监听回环地址；关闭页面即停止服务。

using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenUtau.Classic;
using OpenUtau.Core;
using OpenUtauMobile.Plugin.Abstractions;

namespace RvcVoice;

/// <summary>一个 RVC 歌手在设置页里的摘要。</summary>
internal sealed record RvcSingerEntry(string Directory, string Name, IReadOnlyList<string> Guides, string ActiveGuide);

/// <summary>引导声库设置服务；生命周期跟随宿主打开的设置页。</summary>
internal sealed class RvcGuideSettingsSession : IPluginWebSettingsSession
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource lifetime = new();
    private readonly PluginWebSettingsContext context;
    private readonly Task loop;

    private RvcGuideSettingsSession(PluginWebSettingsContext context, TcpListener listener)
    {
        this.context = context;
        this.listener = listener;
        Address = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        loop = Task.Run(() => AcceptAsync(lifetime.Token));
    }

    /// <inheritdoc/>
    public Uri Address { get; }

    /// <inheritdoc/>
    public bool ReloadResourcesOnClose => true;

    /// <summary>启动服务并返回会话。</summary>
    internal static IPluginWebSettingsSession Start(PluginWebSettingsContext context)
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return new RvcGuideSettingsSession(context, listener);
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        try
        {
            listener.Stop();
        }
        catch (Exception)
        {
            // 已停止
        }
        try
        {
            await loop.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // 关闭阶段的异常不影响页面退出
        }
        lifetime.Dispose();
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }
            _ = Task.Run(() => HandleAsync(client, token), token);
        }
    }

    private async Task HandleAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                using NetworkStream stream = client.GetStream();
                string? requestLine = await ReadLineAsync(stream, token).ConfigureAwait(false);
                if (requestLine == null)
                {
                    return;
                }
                Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    string? line = await ReadLineAsync(stream, token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(line))
                    {
                        break;
                    }
                    int colon = line.IndexOf(':');
                    if (colon > 0)
                    {
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                    }
                }
                int contentLength = headers.TryGetValue("Content-Length", out string? length) &&
                    int.TryParse(length, out int parsed) ? parsed : 0;
                string body = string.Empty;
                if (contentLength > 0 && contentLength < 1 << 20)
                {
                    byte[] buffer = new byte[contentLength];
                    int read = 0;
                    while (read < contentLength)
                    {
                        int chunk = await stream.ReadAsync(buffer.AsMemory(read, contentLength - read), token)
                            .ConfigureAwait(false);
                        if (chunk <= 0)
                        {
                            break;
                        }
                        read += chunk;
                    }
                    body = Encoding.UTF8.GetString(buffer, 0, read);
                }

                string[] parts = requestLine.Split(' ');
                string method = parts[0];
                string target = parts.Length > 1 ? parts[1] : "/";
                (string path, Dictionary<string, string> query) = SplitTarget(target);

                if (method == "POST" && path == "/singer")
                {
                    string message = Save(body);
                    await WriteAsync(stream, 303, "text/plain; charset=utf-8", string.Empty,
                        ("Location", "/?msg=" + Uri.EscapeDataString(message))).ConfigureAwait(false);
                    return;
                }
                if (path == "/" )
                {
                    string page = RenderList(query.TryGetValue("msg", out string? message) ? message : string.Empty);
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", page).ConfigureAwait(false);
                    return;
                }
                if (path == "/singer")
                {
                    string directory = query.TryGetValue("p", out string? encoded) ? encoded : string.Empty;
                    string page = RenderEditor(directory);
                    await WriteAsync(stream, 200, "text/html; charset=utf-8", page).ConfigureAwait(false);
                    return;
                }
                await WriteAsync(stream, 404, "text/plain; charset=utf-8", "not found").ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                context.Log.Write(new("amucn.rvcvoice.settings.request", exception.Message), exception);
            }
        }
    }

    private static string Save(string body)
    {
        Dictionary<string, List<string>> form = ParseForm(body);
        if (!form.TryGetValue("dir", out List<string>? dirs) || dirs.Count == 0)
        {
            return "缺少歌手目录";
        }
        string directory = dirs[0];
        if (!Directory.Exists(directory))
        {
            return "歌手目录已不存在";
        }
        string manifestPath = Path.Combine(directory, RvcVoiceIds.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return "不是 RVC 歌手目录";
        }
        RvcVoiceManifest? manifest = JsonSerializer.Deserialize<RvcVoiceManifest>(File.ReadAllText(manifestPath));
        if (manifest == null)
        {
            return "清单解析失败";
        }

        List<string> guides = form.TryGetValue("guides", out List<string>? picked) ? picked : new List<string>();
        // 只接受真实存在、且确实含 oto.ini 的目录，避免写进无效路径。
        List<string> valid = guides
            .Where(item => Directory.Exists(item) &&
                File.Exists(Path.Combine(item, VoicebankLoader.kOtoIni)) &&
                File.Exists(Path.Combine(item, VoicebankLoader.kCharTxt)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        manifest.Guides = valid;
        manifest.Guide = valid.Count > 0 ? valid[0] : string.Empty;
        if (form.TryGetValue("name", out List<string>? names) && names.Count > 0 && !string.IsNullOrWhiteSpace(names[0]))
        {
            manifest.Name = names[0].Trim();
        }
        if (form.TryGetValue("author", out List<string>? authors) && authors.Count > 0)
        {
            manifest.Author = authors[0].Trim();
        }
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        return valid.Count > 0 ? "已保存，当前引导：" + Path.GetFileName(valid[0].TrimEnd(Path.DirectorySeparatorChar)) : "已清空引导（将退回正弦源）";
    }

    private string RenderList(string message)
    {
        IReadOnlyList<RvcSingerEntry> singers = EnumerateSingers();
        StringBuilder html = new();
        string notice = message.Length > 0 ? $"<p class=\"ok\">{WebUtility.HtmlEncode(message)}</p>" : string.Empty;
        html.Append(Page("RVC 歌手设置",
            "<p class=\"hint\">这里可以随时更换歌手的引导声库，不需要重装。勾选多个时，列表顺序中第一个存在的生效，其余作为备选。</p>"
            + notice + "<div class=\"list\">"));
        if (singers.Count == 0)
        {
            html.Append("<p class=\"hint\">还没有 RVC 歌手。先在「歌手管理 → + → RVC」里安装一个。</p>");
        }
        foreach (RvcSingerEntry singer in singers)
        {
            string href = "/singer?p=" + Uri.EscapeDataString(singer.Directory);
            string active = string.IsNullOrEmpty(singer.ActiveGuide)
                ? "未设置（正弦源，唱不出词）"
                : Path.GetFileName(singer.ActiveGuide.TrimEnd(Path.DirectorySeparatorChar));
            html.Append($"<a class=\"card\" href=\"{href}\">"
                + $"<div class=\"name\">{WebUtility.HtmlEncode(singer.Name)}</div>"
                + $"<div class=\"meta\">引导：{WebUtility.HtmlEncode(active)} · 备选 {Math.Max(singer.Guides.Count - 1, 0)} 个</div>"
                + "</a>");
        }
        html.Append("</div></body></html>");
        return html.ToString();
    }

    private string RenderEditor(string directory)
    {
        string manifestPath = Path.Combine(directory, RvcVoiceIds.ManifestFileName);
        if (!File.Exists(manifestPath))
        {
            return Page("未找到歌手", "<p class=\"hint\">目录不存在或不是 RVC 歌手。</p><p><a class=\"back\" href=\"/\">返回</a></p>");
        }
        RvcVoiceManifest manifest = JsonSerializer.Deserialize<RvcVoiceManifest>(File.ReadAllText(manifestPath))
            ?? new RvcVoiceManifest();
        List<string> selected = (manifest.Guides ?? new List<string>()).ToList();
        if (selected.Count == 0 && !string.IsNullOrWhiteSpace(manifest.Guide))
        {
            selected.Add(manifest.Guide);
        }

        StringBuilder html = new();
        html.Append(Page(manifest.Name.Length > 0 ? manifest.Name : "RVC 歌手",
            "<form method=\"post\" action=\"/singer\">"
            + $"<input type=\"hidden\" name=\"dir\" value=\"{WebUtility.HtmlEncode(directory)}\">"
            + "<p class=\"hint\">勾选要保留的引导声库（可多选）。顺序即优先级：第一个存在的生效。</p>"));
        List<(string Path, string Label, bool Selected)> candidates = EnumerateGuides(selected);
        if (candidates.Count == 0)
        {
            html.Append("<p class=\"hint\">还没有可用的 UTAU 声库。先装一个 UTAU 歌手再来。</p>");
        }
        foreach ((string path, string label, bool isSelected) in candidates)
        {
            string check = isSelected ? " checked" : string.Empty;
            string badge = isSelected ? "<span class=\"badge\">已选</span>" : string.Empty;
            html.Append($"<label class=\"row\"><input type=\"checkbox\" name=\"guides\" value=\"{WebUtility.HtmlEncode(path)}\"{check}>"
                + $"<span class=\"label\">{WebUtility.HtmlEncode(label)}</span>{badge}</label>");
        }
        html.Append($"<h3>歌手信息</h3>"
            + $"<label class=\"field\"><span>名称</span><input name=\"name\" value=\"{WebUtility.HtmlEncode(manifest.Name)}\"></label>"
            + $"<label class=\"field\"><span>作者</span><input name=\"author\" value=\"{WebUtility.HtmlEncode(manifest.Author)}\"></label>"
            + "<button type=\"submit\">保存</button><p><a class=\"back\" href=\"/\">返回列表</a></p></form></body></html>");
        return html.ToString();
    }

    private IReadOnlyList<RvcSingerEntry> EnumerateSingers()
    {
        List<RvcSingerEntry> result = new();
        foreach (string root in PathManager.Inst.SingersPaths)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                string manifestPath = Path.Combine(directory, RvcVoiceIds.ManifestFileName);
                if (!File.Exists(manifestPath))
                {
                    continue;
                }
                try
                {
                    RvcVoiceManifest? manifest = JsonSerializer.Deserialize<RvcVoiceManifest>(File.ReadAllText(manifestPath));
                    if (manifest == null)
                    {
                        continue;
                    }
                    List<string> guides = (manifest.Guides ?? new List<string>()).ToList();
                    if (guides.Count == 0 && !string.IsNullOrWhiteSpace(manifest.Guide))
                    {
                        guides.Add(manifest.Guide);
                    }
                    string active = guides.FirstOrDefault(item => Directory.Exists(Path.IsPathRooted(item) ? item : Path.Combine(directory, item))) ?? string.Empty;
                    result.Add(new RvcSingerEntry(directory,
                        string.IsNullOrWhiteSpace(manifest.Name) ? Path.GetFileName(directory) : manifest.Name,
                        guides, active));
                }
                catch (Exception)
                {
                    // 单个清单损坏不影响其它条目
                }
            }
        }
        return result;
    }

    private List<(string Path, string Label, bool Selected)> EnumerateGuides(IReadOnlyList<string> selected)
    {
        List<(string, string, bool)> result = new();
        HashSet<string> selectedSet = selected
            .Select(item => Path.IsPathRooted(item) ? Path.GetFullPath(item) : item)
            .ToHashSet(StringComparer.Ordinal);
        foreach (string root in PathManager.Inst.SingersPaths)
        {
            if (!Directory.Exists(root))
            {
                continue;
            }
            IEnumerable<Voicebank> banks;
            try
            {
                banks = new VoicebankLoader(root).SearchAll();
            }
            catch (Exception)
            {
                continue;
            }
            foreach (Voicebank bank in banks)
            {
                string location = Path.GetDirectoryName(bank.File) ?? string.Empty;
                if (!File.Exists(Path.Combine(location, VoicebankLoader.kOtoIni)) ||
                    File.Exists(Path.Combine(location, RvcVoiceIds.ManifestFileName)))
                {
                    continue;
                }
                string full = Path.GetFullPath(location);
                string label = string.IsNullOrWhiteSpace(bank.Name) ? Path.GetFileName(location) : bank.Name;
                result.Add((full, label, selectedSet.Contains(full)));
            }
        }
        return result;
    }

    private const string Css = """
        :root { color-scheme: dark; }
        body { font-family: system-ui, sans-serif; margin: 0; padding: 16px; background: #14161a; color: #e8eaee; }
        h1 { font-size: 18px; margin: 4px 0 12px; }
        h3 { font-size: 15px; margin: 20px 0 8px; color: #c7ccd6; }
        .hint { color: #9aa3b2; font-size: 13px; line-height: 1.5; }
        .ok { color: #8fe3a5; font-size: 13px; }
        .list { display: flex; flex-direction: column; gap: 10px; }
        .card { display: block; padding: 12px 14px; border-radius: 12px; background: #1d2026;
                color: inherit; text-decoration: none; border: 1px solid #2a2e36; }
        .name { font-size: 15px; font-weight: 600; }
        .meta { color: #9aa3b2; font-size: 12px; margin-top: 4px; }
        .row { display: flex; align-items: center; gap: 10px; padding: 10px 12px; margin-bottom: 8px;
                background: #1d2026; border: 1px solid #2a2e36; border-radius: 10px; }
        .label { flex: 1; font-size: 14px; }
        .badge { font-size: 11px; color: #f0c040; }
        .field { display: flex; flex-direction: column; gap: 6px; margin: 12px 0; }
        .field span { color: #9aa3b2; font-size: 12px; }
        input:not([type=checkbox]) { background: #1d2026; color: #e8eaee; border: 1px solid #2a2e36;
                border-radius: 10px; padding: 10px; font-size: 14px; }
        button { margin-top: 16px; width: 100%; padding: 12px; border-radius: 12px; border: 0;
                background: #3b6df0; color: #fff; font-size: 15px; }
        .back { color: #8ab4ff; text-decoration: none; }
        """;

    private static string Page(string title, string body) => $$"""
        <!doctype html>
        <html lang="zh-CN"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{WebUtility.HtmlEncode(title)}}</title>
        <style>{{Css}}</style></head><body>
        <h1>{{WebUtility.HtmlEncode(title)}}</h1>
        {{body}}
        """;

    private static (string Path, Dictionary<string, string> Query) SplitTarget(string target)
    {
        int question = target.IndexOf('?');
        string path = question < 0 ? target : target[..question];
        Dictionary<string, string> query = new(StringComparer.Ordinal);
        if (question >= 0)
        {
            foreach (string pair in target[(question + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = pair.IndexOf('=');
                string key = equals < 0 ? pair : pair[..equals];
                string value = equals < 0 ? string.Empty : pair[(equals + 1)..];
                query[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value.Replace('+', ' '));
            }
        }
        return (path, query);
    }

    private static Dictionary<string, List<string>> ParseForm(string body)
    {
        Dictionary<string, List<string>> result = new(StringComparer.Ordinal);
        foreach (string pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=');
            string key = equals < 0 ? pair : pair[..equals];
            string value = equals < 0 ? string.Empty : pair[(equals + 1)..];
            key = Uri.UnescapeDataString(key);
            value = Uri.UnescapeDataString(value.Replace('+', ' '));
            if (!result.TryGetValue(key, out List<string>? list))
            {
                result[key] = list = new List<string>();
            }
            list.Add(value);
        }
        return result;
    }

    private static async Task<string?> ReadLineAsync(NetworkStream stream, CancellationToken token)
    {
        List<byte> buffer = new();
        byte[] single = new byte[1];
        while (true)
        {
            int read = await stream.ReadAsync(single, token).ConfigureAwait(false);
            if (read <= 0)
            {
                return buffer.Count == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
            }
            if (single[0] == (byte)'\n')
            {
                if (buffer.Count > 0 && buffer[^1] == (byte)'\r')
                {
                    buffer.RemoveAt(buffer.Count - 1);
                }
                return Encoding.UTF8.GetString(buffer.ToArray());
            }
            buffer.Add(single[0]);
            if (buffer.Count > 8192)
            {
                return null;
            }
        }
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string contentType, string body,
        (string Name, string Value)? header = null)
    {
        byte[] payload = Encoding.UTF8.GetBytes(body);
        StringBuilder head = new();
        head.Append("HTTP/1.1 ").Append(status).Append(status == 303 ? " See Other\r\n" : " OK\r\n");
        head.Append("Content-Type: ").Append(contentType).Append("\r\n");
        head.Append("Content-Length: ").Append(payload.Length).Append("\r\n");
        head.Append("Cache-Control: no-store\r\n");
        if (header is { } extra)
        {
            head.Append(extra.Name).Append(": ").Append(extra.Value).Append("\r\n");
        }
        head.Append("Connection: close\r\n\r\n");
        byte[] headBytes = Encoding.UTF8.GetBytes(head.ToString());
        await stream.WriteAsync(headBytes).ConfigureAwait(false);
        if (payload.Length > 0)
        {
            await stream.WriteAsync(payload).ConfigureAwait(false);
        }
    }
}
