// 帮助与教程：本机回环 HTTP 服务，提供一份内置的中文教程页。
// 只监听 127.0.0.1，随页面打开/关闭，不写任何用户数据。

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OpenUtauMobile.Services.Help;

/// <summary>内置帮助页的本机服务。</summary>
internal sealed class HelpWebServer : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task loop;

    private HelpWebServer(TcpListener listener)
    {
        this.listener = listener;
        Address = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/");
        loop = Task.Run(() => AcceptAsync(lifetime.Token));
    }

    /// <summary>页面地址。</summary>
    internal Uri Address { get; }

    /// <summary>启动服务。</summary>
    internal static HelpWebServer Start()
    {
        TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return new HelpWebServer(listener);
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
            // 关闭阶段忽略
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

    private static async Task HandleAsync(TcpClient client, CancellationToken token)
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
                // 只关心请求行，其余头部读到空行为止。
                while (true)
                {
                    string? line = await ReadLineAsync(stream, token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(line))
                    {
                        break;
                    }
                }
                byte[] payload = Encoding.UTF8.GetBytes(TutorialPage.Html);
                StringBuilder head = new();
                head.Append("HTTP/1.1 200 OK\r\n");
                head.Append("Content-Type: text/html; charset=utf-8\r\n");
                head.Append("Content-Length: ").Append(payload.Length).Append("\r\n");
                head.Append("Cache-Control: no-store\r\n");
                head.Append("Connection: close\r\n\r\n");
                await stream.WriteAsync(Encoding.UTF8.GetBytes(head.ToString()), token).ConfigureAwait(false);
                await stream.WriteAsync(payload, token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 单次请求失败不影响后续
            }
        }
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
}
