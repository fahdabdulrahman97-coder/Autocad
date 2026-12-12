// OpenNest for AutoCAD - runs opennest_job (in the background, at below-normal priority)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace OpenNest.AutoCAD.Core;

public static class Solver
{
    const int CacheSize = 32;
    static readonly Dictionary<string, string> _cache = new();
    static readonly Queue<string> _cacheOrder = new();
    static int _seq;

    public static void ClearCache() { lock (_cache) { _cache.Clear(); _cacheOrder.Clear(); } }

    static string Key(string job, int wall)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(wall.ToString(CultureInfo.InvariantCulture) + "\n" + job));
        return Convert.ToHexString(h);
    }

    static string TempDir()
    {
        string d = Path.Combine(Path.GetTempPath(), "OpenNest");
        Directory.CreateDirectory(d);
        return d;
    }

    static void TryDelete(string f) { try { if (File.Exists(f)) File.Delete(f); } catch (Exception) { } }

    static void Touch(string f) { try { File.WriteAllText(f, ""); } catch (Exception) { } }

    /// <summary>Runs one job. Live layouts go to onLive while it runs. stop(): the user asked to stop
    /// (the solver is told to stop and its best layout so far is returned). abort: the whole run is
    /// dropped (OperationCanceledException). Results of finished runs are cached by job text, so
    /// the same job again (parts moved, other objects edited) gives its result at once.</summary>
    public static SolveResult Run(string exe, string jobText, int wall, IReadOnlyList<PartGroup> parts, int[] copyPart,
                                  Func<bool> stop, CancellationToken abort, Action<LiveFrame> onLive,
                                  out string log, out bool oldExe)
    {
        log = "";
        oldExe = false;
        string key = Key(jobText, wall);
        string cached = null;
        lock (_cache) _cache.TryGetValue(key, out cached);
        if (cached != null)
        {
            var r = Job.ParseResult(cached, parts);
            onLive?.Invoke(FrameOf(r, copyPart));
            return r;
        }

        int n = Interlocked.Increment(ref _seq);
        string dir = TempDir(), tag = Environment.ProcessId + "_" + n;
        string job = Path.Combine(dir, "job_" + tag + ".json");
        string res = Path.Combine(dir, "result_" + tag + ".json");
        string live = Path.Combine(dir, "live_" + tag + ".json");
        string read = live + ".read";
        string cancel = Path.Combine(dir, "cancel_" + tag);
        var files = new[] { job, res, live, read, cancel };
        foreach (var f in files) TryDelete(f);
        var err = new StringBuilder();
        Process proc = null;
        try
        {
            File.WriteAllText(job, jobText);
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in new[] { job, res, "--max-wall", wall.ToString(CultureInfo.InvariantCulture), "--grace", "3",
                                       "--live", live, "--interval", "0.2", "--cancel-file", cancel })
                psi.ArgumentList.Add(a);
            proc = new Process { StartInfo = psi };
            proc.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
            proc.OutputDataReceived += (s, e) => { };
            proc.Start();
            try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch (Exception) { }
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();

            var clock = Stopwatch.StartNew();
            bool stopSent = false, haveLive = false;
            while (!proc.WaitForExit(100))
            {
                if (abort.IsCancellationRequested)
                {
                    Touch(cancel);
                    try { proc.Kill(true); } catch (Exception) { }
                    abort.ThrowIfCancellationRequested();
                }
                if (!stopSent && (stop() || clock.Elapsed.TotalSeconds > wall + 30))
                {
                    Touch(cancel);          // the solver stops within a few seconds and writes its best layout
                    stopSent = true;
                }
                if (clock.Elapsed.TotalSeconds > wall + 60)
                {
                    try { proc.Kill(true); } catch (Exception) { }
                    break;
                }
                // The solver writes live.tmp and renames it over live; on Windows that fails while live is
                // open, so live is never opened here: it is renamed to .read first, then read.
                if (File.Exists(live))
                {
                    try
                    {
                        File.Move(live, read, true);
                        var f = Job.ParseLive(File.ReadAllText(read), copyPart, parts);
                        if (f != null) { haveLive = true; onLive?.Invoke(f); }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
                if (!haveLive && clock.Elapsed.TotalSeconds > 0.5)
                {
                    lock (err)
                        if (err.ToString().Contains("unknown option --live")) { oldExe = true; }
                    if (oldExe) { try { proc.Kill(true); } catch (Exception) { } break; }
                }
            }
            try { proc.WaitForExit(); } catch (Exception) { }
            lock (err) log = err.ToString().Trim();
            if (oldExe || log.Contains("unknown option --live")) { oldExe = true; return new SolveResult { Status = "error", Error = "old opennest_job.exe" }; }
            if (!File.Exists(res))
                return new SolveResult { Status = "error", Error = "the solver stopped without a result" };
            string text = File.ReadAllText(res);
            var result = Job.ParseResult(text, parts);
            // runs the user stopped are not cached: they may be worse than the job deserves
            // ("cancelled" alone is normal: Freeform runs until its time limit)
            if (!stopSent && !stop() && result.Usable)
                lock (_cache)
                {
                    if (!_cache.ContainsKey(key))
                    {
                        _cacheOrder.Enqueue(key);
                        while (_cacheOrder.Count > CacheSize) _cache.Remove(_cacheOrder.Dequeue());
                    }
                    _cache[key] = text;
                }
            if (result.Usable) onLive?.Invoke(FrameOf(result, copyPart));
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new SolveResult { Status = "error", Error = "could not run opennest_job.exe: " + ex.Message };
        }
        finally
        {
            try { if (proc != null && !proc.HasExited) proc.Kill(true); } catch (Exception) { }
            proc?.Dispose();
            foreach (var f in files) TryDelete(f);
        }
    }

    /// <summary>A result as a live frame (cached results, and the final layout of a run).</summary>
    static LiveFrame FrameOf(SolveResult r, int[] copyPart)
    {
        if (!r.Usable || r.Pl.Count != copyPart.Length) return null;
        // copy i of the job takes the next placement of its part, whatever order the result lists them in
        var byPart = r.Pl.GroupBy(p => p.Part).ToDictionary(g => g.Key, g => new Queue<Placement>(g));
        var f = new LiveFrame { CopyPart = copyPart, Layout = new(r.Pl.Count) };
        foreach (int part in copyPart)
        {
            if (!byPart.TryGetValue(part, out var q) || q.Count == 0) return null;
            var p = q.Dequeue();
            f.Layout.Add((p.Sheet, p.X, p.Y, p.A));
        }
        return f;
    }
}
