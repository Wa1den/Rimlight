using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Rimlight.Capture;
using Rimlight.Text;

namespace Rimlight;

/// <summary>
/// Installs a release in place of the running file: download next to it, check the digest,
/// swap the files by renaming, start the new copy and hand over to it.
///
/// A running exe cannot be overwritten or deleted, but it can be renamed on the same volume.
/// So the new file is downloaded beside the old one as .new, the running file becomes .old,
/// and .new takes its name. The path stays the same, so the autostart entry and any
/// shortcut keep working without being touched. The .old file is deleted by the new copy
/// once the old process has gone.
///
/// The old copy does not leave until the new one reports in. A new file can fail to start
/// because an antivirus holds it or because the runtime it needs is missing, and without the
/// wait the strip would stay dark until someone noticed. If the report does not come, the files are
/// swapped back and the old copy carries on.
/// </summary>
static class Updater
{
    /// <summary>Command-line flag for the new copy, followed by the old copy's process id.</summary>
    public const string AfterUpdateArg = "--after-update";

    /// <summary>
    /// How long the old copy waits for the new one. Its window took 0.7 s to appear in the
    /// startup measurement of 1.12.1; a fresh 28 MB file is scanned by the antivirus first;
    /// how long that takes was not measured.
    /// </summary>
    static readonly TimeSpan HandOffTimeout = TimeSpan.FromSeconds(15);

    static string? Exe => Environment.ProcessPath;

    static string NewPath(string exe) => exe + ".new";
    static string OldPath(string exe) => exe + ".old";

    static string EventName(int pid) => $"Local\\Rimlight.Updated.{pid}";

    /// <summary>
    /// The part of an install the release itself cannot settle: whether this copy may
    /// replace its own file. Null when it may; otherwise the reason, for the window.
    /// </summary>
    public static string? WhyNot(Release release)
    {
        if (release.ExeUrl == null || release.Sha256 == null) return Loc.T("update.manual.asset");

        string? exe = Exe;
        // запуск через dotnet: файл программы - это сам dotnet.exe
        if (exe == null || Path.GetFileName(exe).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            return Loc.T("update.manual.folder");

        try
        {
            string probe = Path.Combine(Path.GetDirectoryName(exe)!, ".rimlight-write-test");
            File.WriteAllBytes(probe, Array.Empty<byte>());
            File.Delete(probe);
            return null;
        }
        catch (Exception ex)
        {
            Log(Loc.P("в папку программы писать нельзя: ", "the program folder is not writable: ") + ex.Message);
            return Loc.T("update.manual.folder");
        }
    }

    /// <summary>
    /// Downloads the release file to .new beside the program and checks it against the
    /// digest from the same release. The digest guards against a short or damaged download,
    /// not against a release that was tampered with: both come from the same place.
    /// </summary>
    /// <returns>Null on success, or what went wrong, for the window.</returns>
    public static async Task<string?> DownloadAsync(Release release, Version current,
        IProgress<(long Done, long Total)> progress, CancellationToken cancel)
    {
        string target = NewPath(Exe!);
        try
        {
            // своя копия клиента: тело в десятки мегабайт не укладывается в 10 с проверки
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            using var request = new HttpRequestMessage(HttpMethod.Get, release.ExeUrl);
            request.Headers.UserAgent.ParseAdd(UpdateCheck.UserAgent(current));

            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel);
            response.EnsureSuccessStatusCode();
            long total = response.Content.Headers.ContentLength ?? release.Size;

            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var input = await response.Content.ReadAsStreamAsync(cancel))
            await using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
            {
                var buffer = new byte[1 << 16];
                long done = 0;
                long lastReport = 0;
                int read;

                // от зависшего соединения: без данных 30 с - обрыв
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                stall.CancelAfter(TimeSpan.FromSeconds(30));
                while ((read = await input.ReadAsync(buffer, stall.Token)) > 0)
                {
                    stall.CancelAfter(TimeSpan.FromSeconds(30));
                    sha.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), cancel);
                    done += read;
                    if (done - lastReport >= 1 << 18 || done == total)
                    {
                        progress.Report((done, total));
                        lastReport = done;
                    }
                }
                progress.Report((done, total));
            }

            string got = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            if (got != release.Sha256)
            {
                Log(Loc.P($"контрольная сумма не совпала: {got}, в релизе {release.Sha256}",
                          $"digest mismatch: {got}, the release says {release.Sha256}"));
                TryDelete(target);
                return Loc.T("update.failed.hash");
            }

            Log(Loc.P($"скачана версия {release.Version.ToString(3)}, контрольная сумма совпала",
                      $"version {release.Version.ToString(3)} downloaded, digest matches"));
            return null;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            TryDelete(target);
            return null;
        }
        catch (Exception ex)
        {
            Log(Loc.P("скачивание не удалось: ", "download failed: ") + ex.Message);
            TryDelete(target);
            return string.Format(Loc.T("update.failed.download"), ex.Message);
        }
    }

    /// <summary>Puts the downloaded file in place of the running one. Null on success.</summary>
    public static string? Swap()
    {
        string exe = Exe!;
        try
        {
            File.Move(exe, OldPath(exe), overwrite: true);
        }
        catch (Exception ex)
        {
            Log(Loc.P("не удалось переименовать файл программы: ", "could not rename the program file: ") + ex.Message);
            TryDelete(NewPath(exe));
            return string.Format(Loc.T("update.failed.swap"), ex.Message);
        }

        try
        {
            File.Move(NewPath(exe), exe);
            return null;
        }
        catch (Exception ex)
        {
            Log(Loc.P("не удалось поставить новый файл: ", "could not put the new file in place: ") + ex.Message);
            Undo();
            return string.Format(Loc.T("update.failed.swap"), ex.Message);
        }
    }

    /// <summary>Brings the running file back under its own name after a failed start.</summary>
    static void Undo()
    {
        string exe = Exe!;
        // процесс новой копии только что вышел или снят, файл может быть занят ещё миг
        for (int i = 0; i < 20; i++)
        {
            try
            {
                if (File.Exists(exe)) File.Delete(exe);
                File.Move(OldPath(exe), exe);
                Log(Loc.P("прежний файл программы возвращён", "the previous program file is back in place"));
                return;
            }
            catch when (i < 19)
            {
                Thread.Sleep(250);
            }
            catch (Exception ex)
            {
                Log(Loc.P("не удалось вернуть прежний файл: ", "could not put the previous file back: ") + ex.Message);
            }
        }
    }

    /// <summary>
    /// Starts the new copy and waits for it to report in. The caller has already saved the
    /// settings and closed the port, since the new copy opens it on its way up.
    /// </summary>
    /// <returns>Null when the new copy is running; otherwise what happened.</returns>
    public static async Task<string?> HandOffAsync(bool minimized)
    {
        string exe = Exe!;
        int pid = Environment.ProcessId;
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(pid));

        Process child;
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false };
            start.ArgumentList.Add(AfterUpdateArg);
            start.ArgumentList.Add(pid.ToString());
            if (minimized) start.ArgumentList.Add(RuntimeWatch.MinimizedArg);
            child = Process.Start(start) ?? throw new InvalidOperationException("Process.Start returned null");
        }
        catch (Exception ex)
        {
            Log(Loc.P("новая копия не запустилась: ", "the new copy did not start: ") + ex.Message);
            Undo();
            return ex.Message;
        }

        using (child)
        {
            // вне потока окна: ожидание, снятие процесса и возврат файла занимают секунды
            return await Task.Run(() =>
            {
                string? failure = WaitForReport(ready, child);
                if (failure == null)
                {
                    Log(Loc.P("новая копия запустилась, эта завершается", "the new copy is up, this one is leaving"));
                    return null;
                }

                Log(failure);
                if (!child.HasExited)
                {
                    try { child.Kill(); child.WaitForExit(5000); } catch { }
                }
                Undo();
                return failure;
            });
        }
    }

    static string? WaitForReport(EventWaitHandle ready, Process child)
    {
        var until = DateTime.UtcNow + HandOffTimeout;
        while (DateTime.UtcNow < until)
        {
            if (ready.WaitOne(100)) return null;
            if (child.HasExited)
                return ready.WaitOne(0) ? null : Loc.P($"новая копия вышла с кодом {child.ExitCode}",
                                                      $"the new copy exited with code {child.ExitCode}");
        }
        return Loc.P($"новая копия не ответила за {HandOffTimeout.TotalSeconds:0} с",
                     $"the new copy did not report in within {HandOffTimeout.TotalSeconds:0} s");
    }

    /// <summary>The old copy's process id, when this one was started by an update.</summary>
    public static int? StartedBy()
    {
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, AfterUpdateArg);
        return i > 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out int pid) ? pid : null;
    }

    /// <summary>Tells the old copy that this one is up, so that it can leave.</summary>
    public static void ReportIn(int oldPid)
    {
        try
        {
            using var ready = EventWaitHandle.OpenExisting(EventName(oldPid));
            ready.Set();
        }
        catch (Exception ex)
        {
            // старая копия уже вышла или не ждёт: сообщать некому
            Log(Loc.P("старая копия не ждёт: ", "the old copy is not waiting: ") + ex.Message);
        }
    }

    /// <summary>
    /// Deletes what an update left behind: the previous file, once the process that ran
    /// from it has gone, and a download that never made it into place.
    /// </summary>
    public static void Tidy(int? oldPid)
    {
        string? exe = Exe;
        if (exe == null) return;

        Task.Run(() =>
        {
            if (oldPid is int pid)
            {
                try
                {
                    using var old = Process.GetProcessById(pid);
                    old.WaitForExit(30000);
                }
                catch (ArgumentException) { }   // уже вышла
                catch (Exception ex) { Log(ex.Message); }
            }

            for (int i = 0; i < 10 && File.Exists(OldPath(exe)); i++)
            {
                if (TryDelete(OldPath(exe))) break;
                Thread.Sleep(500);
            }
            TryDelete(NewPath(exe));
        });
    }

    static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    static void Log(string message) => ProbeLog.Log(Loc.P("обновление", "update"), message);
}
