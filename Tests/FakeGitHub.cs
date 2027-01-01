using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

/// <summary>Local smart-HTTP git server. Repository "owner/name.git" accepts only the token "token-owner".</summary>
sealed class FakeGitHub : IDisposable
{
    readonly HttpListener http = new();
    readonly string root;
    public string Url { get; }

    public FakeGitHub(string root)
    {
        this.root = root;
        var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
        Url = $"http://127.0.0.1:{port}";
        http.Prefixes.Add(Url + "/");
        http.Start();
        _ = Task.Run(async () => { while (http.IsListening) { try { var c = await http.GetContextAsync(); _ = Task.Run(() => Serve(c)); } catch { } } });
    }

    async Task Serve(HttpListenerContext c)
    {
        var path = c.Request.Url!.AbsolutePath;
        var owner = path.Split('/')[1];
        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:token-" + owner));
        if (c.Request.Headers["Authorization"] != expected)
        {
            c.Response.StatusCode = 401;
            c.Response.AddHeader("WWW-Authenticate", "Basic realm=\"fake\"");
            c.Response.Close();
            return;
        }
        var body = new MemoryStream();
        await c.Request.InputStream.CopyToAsync(body);
        if (c.Request.Headers["Content-Encoding"] == "gzip")
        {
            body.Position = 0;
            var plain = new MemoryStream();
            using (var z = new System.IO.Compression.GZipStream(body, System.IO.Compression.CompressionMode.Decompress)) z.CopyTo(plain);
            body = plain;
        }
        var info = new ProcessStartInfo("git", "http-backend") { RedirectStandardInput = true, RedirectStandardOutput = true };
        info.Environment["GIT_PROJECT_ROOT"] = root;
        info.Environment["GIT_HTTP_EXPORT_ALL"] = "1";
        info.Environment["REMOTE_USER"] = owner;
        info.Environment["PATH_INFO"] = path;
        info.Environment["QUERY_STRING"] = c.Request.Url.Query.TrimStart('?');
        info.Environment["REQUEST_METHOD"] = c.Request.HttpMethod;
        info.Environment["CONTENT_TYPE"] = c.Request.ContentType ?? "";
        info.Environment["CONTENT_LENGTH"] = body.Length.ToString();
        using var p = Process.Start(info)!;
        var output = new MemoryStream();
        var reading = p.StandardOutput.BaseStream.CopyToAsync(output);
        await p.StandardInput.BaseStream.WriteAsync(body.ToArray());
        p.StandardInput.Close();
        await reading;
        var bytes = output.ToArray();
        var split = bytes.AsSpan().IndexOf("\r\n\r\n"u8);
        foreach (var line in Encoding.ASCII.GetString(bytes, 0, split).Split("\r\n"))
        {
            var kv = line.Split(": ", 2);
            if (kv[0] == "Status") c.Response.StatusCode = int.Parse(kv[1].Split(' ')[0]);
            else if (kv[0] == "Content-Type") c.Response.ContentType = kv[1];
        }
        c.Response.OutputStream.Write(bytes, split + 4, bytes.Length - split - 4);
        c.Response.Close();
    }

    public void Dispose() => http.Stop();
}
