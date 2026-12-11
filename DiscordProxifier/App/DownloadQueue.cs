using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DiscordUnblocker
{
    // The attachment downloads of this session: one at a time, in the order they were added.
    // A failed or canceled item doesn't stop the ones after it. Changed is raised for any change
    // (new item, progress, state); the windows rebuild or update their rows from Items.
    public class DownloadQueue
    {
        readonly Downloader downloader;
        public readonly List<DownloadItem> Items = new List<DownloadItem>();
        public event Action Changed;
        public string Folder = Downloader.DownloadsFolder();
        public bool Busy { get; private set; }

        public DownloadQueue(Downloader downloader)
        {
            this.downloader = downloader;
        }

        // Queues every Discord link in the pasted text; returns what was refused (not Discord).
        public List<string> Add(string pastedText)
        {
            List<string> refused;
            List<Uri> links = DiscordLinks.Parse(pastedText, out refused);
            foreach (Uri u in links)
            {
                var item = new DownloadItem { Url = u, FileName = NameHint(u) };
                item.Changed += () => Changed?.Invoke();
                Items.Add(item);
            }
            Changed?.Invoke();
            if (links.Count > 0 && !Busy)
                _ = PumpAsync();
            return refused;
        }

        public void Cancel(DownloadItem item)
        {
            if (item.State == DownloadState.Queued)
            {
                item.State = DownloadState.Canceled;
                item.Error = L.T("dl.canceled");
                item.Raise();
            }
            else if (item.State == DownloadState.Running)
                item.Cancel();
        }

        public void ClearFinished()
        {
            Items.RemoveAll(i => i.State == DownloadState.Done || i.State == DownloadState.Failed || i.State == DownloadState.Canceled);
            Changed?.Invoke();
        }

        async Task PumpAsync()
        {
            Busy = true;
            try
            {
                while (true)
                {
                    DownloadItem next = Items.FirstOrDefault(i => i.State == DownloadState.Queued);
                    if (next == null)
                        break;
                    try
                    {
                        await downloader.RunAsync(next, Folder, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        // RunAsync reports its own failures; this only keeps an unexpected one from
                        // leaving the item "running" and stopping the queue.
                        next.State = DownloadState.Failed;
                        next.Error = ex.Message;
                        next.Raise();
                    }
                }
            }
            finally
            {
                Busy = false;
                Changed?.Invoke();
            }
        }

        // What the row shows before the server names the file.
        static string NameHint(Uri u)
        {
            string last = u.Segments.Length > 0 ? Uri.UnescapeDataString(u.Segments[u.Segments.Length - 1].Trim('/')) : "";
            return last.Length > 0 ? last : u.Host;
        }
    }
}
