using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
namespace Nexus;

public record ProcResult(bool Ok, string Out, string Err)
{
    /// <summary>What to show a person: stdout on success (stderr if stdout is empty), stderr on failure.</summary>
    public string Text => Ok && Out.Length > 0 ? Out : Err.Length > 0 ? Err : Out;
}

public static class ProcessRunner
{
    public static async Task<ProcResult> Run(string exe, IEnumerable<string> args, IDictionary<string, string?>? env = null,
        string? workingDir = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        if (!string.IsNullOrEmpty(workingDir)) info.WorkingDirectory = workingDir;
        foreach (var a in args) info.ArgumentList.Add(a);
        if (env != null)
            foreach (var (k, v) in env)
                if (v == null) info.Environment.Remove(k); else info.Environment[k] = v;

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout ?? TimeSpan.FromMinutes(10));
        try
        {
            using var p = Process.Start(info)!;
            p.StandardInput.Close(); // nothing may wait for keyboard input
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            try
            {
                await p.WaitForExitAsync(limit.Token);
                // A background grandchild can keep the pipes open after the process has exited.
                await Task.WhenAll(o, e).WaitAsync(TimeSpan.FromSeconds(10), limit.Token);
            }
            catch (Exception x) when (x is OperationCanceledException or TimeoutException)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return new(false, "", Localization.T(ct.IsCancellationRequested ? "Операцію скасовано." : "Перевищено час очікування процесу."));
            }
            return new(p.ExitCode == 0, await o, await e);
        }
        catch (System.ComponentModel.Win32Exception x) { return new(false, "", Localization.T("Не вдалося запустити {0}: {1}", exe, x.Message)); }
    }
}
