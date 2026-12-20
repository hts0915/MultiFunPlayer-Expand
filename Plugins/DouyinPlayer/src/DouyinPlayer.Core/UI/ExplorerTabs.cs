using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DouyinPlayer.Core.UI;

internal static class ExplorerTabs
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern nint FindWindowEx(nint parent, nint after, string className, string? title);
    [DllImport("user32.dll")]
    static extern bool PostMessage(nint window, uint message, nint command, nint data);
    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(nint window);

    internal static Task<string> OpenAsync(string[] files, CancellationToken token)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try { done.SetResult(Open(files, token)); }
            catch (OperationCanceledException) { done.TrySetCanceled(token); }
            catch (Exception ex) { done.TrySetException(ex); }
        }) { IsBackground = true, Name = "DouyinPlayer.Explorer" };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return done.Task;
    }

    static string Open(string[] files, CancellationToken token)
    {
        var available = files.Where(f => Path.IsPathFullyQualified(f) && MediaLibraryScanner.IsVideo(f) && File.Exists(f)).ToArray();
        if (available.Length == 0) return "标记的视频已移走或无法访问";
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        dynamic windows = shell.Windows();
        nint frame = 0;
        int opened = 0;
        foreach (string file in available)
        {
            token.ThrowIfCancellationRequested();
            string folder = Path.GetDirectoryName(file)!;
            var before = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (object view in windows) before.Add(view);
            if (frame == 0)
            {
                using var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                {
                    Arguments = $"/n,/select,\"{file}\"",
                    UseShellExecute = false
                });
            }
            else
            {
                // Explorer's new-tab command is window-local. Never send global keystrokes.
                nint child = FindWindowEx(frame, 0, "ShellTabWindowClass", null);
                if (child == 0 || !PostMessage(child, 0x0111, 0xA21B, 0)) break;
            }

            // A ShellWindows entry represents one tab. Only navigate a newly registered view.
            object? created = null;
            bool found = WaitFor(() =>
            {
                foreach (dynamic view in windows)
                {
                    if (before.Contains((object)view)) continue;
                    if (frame != 0 && (nint)(int)view.HWND != frame) continue;
                    if (frame == 0 && !InFolder(view, folder)) continue;
                    created = view;
                    return true;
                }
                return false;
            }, token);
            if (!found || created == null) break;
            dynamic tab = created;
            if (frame == 0) frame = (nint)(int)tab.HWND;
            else tab.Navigate2(folder);
            if (!WaitFor(() =>
            {
                if (!InFolder(tab, folder)) return false;
                dynamic doc = tab.Document;
                dynamic item = doc.Folder.ParseName(Path.GetFileName(file));
                if (item == null) return false;
                doc.SelectItem(item, 1 | 4 | 8 | 16); // Select, deselect others, ensure visible, focus.
                dynamic selected = doc.SelectedItems();
                return selected.Count == 1 && StringComparer.OrdinalIgnoreCase.Equals(file, (string)selected.Item(0).Path);
            }, token)) break;
            opened++;
        }
        if (frame != 0) SetForegroundWindow(frame);
        if (opened < available.Length) return $"已定位 {opened}/{available.Length} 条，资源管理器未能完成标签页定位";
        int missing = files.Length - available.Length;
        return $"已定位 {opened} 条标记视频" + (missing == 0 ? "" : $"，跳过 {missing} 条不可访问的视频");
    }

    static bool InFolder(dynamic tab, string path) =>
        !tab.Busy && StringComparer.OrdinalIgnoreCase.Equals((string)tab.Document.Folder.Self.Path, path);

    static bool WaitFor(Func<bool> ready, CancellationToken token)
    {
        long end = Environment.TickCount64 + 6000;
        do
        {
            token.ThrowIfCancellationRequested();
            try { if (ready()) return true; }
            catch (COMException) { } // Explorer may still be registering or navigating.
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
            token.WaitHandle.WaitOne(80);
        } while (Environment.TickCount64 < end);
        return false;
    }
}
