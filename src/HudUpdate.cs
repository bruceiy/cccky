using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CcckyHud
{
    internal sealed class HudUpdate
    {
        const string Feed = "https://api.github.com/repos/bruceiy/cccky/contents/Windows/";
        internal static readonly Version Current = Assembly.GetExecutingAssembly().GetName().Version;
        internal Version Version;
        internal string Digest;

        static byte[] Fetch(string name, int limit)
        {
            // The legacy .NET compiler defaults to TLS 1.0. Select TLS before creating the request.
            if (ServicePointManager.SecurityProtocol != SecurityProtocolType.SystemDefault)
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            try { return Read("https://raw.githubusercontent.com/bruceiy/cccky/main/Windows/" + name, limit); }
            catch (WebException ex)
            {
                if (ex.Response != null) ex.Response.Close();
                return Read(Feed + name + "?ref=main", limit);
            }
        }

        static byte[] Read(string url, int limit)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "cccky-Codex-HUD";
            req.Accept = "application/vnd.github.raw+json";
            req.AllowAutoRedirect = false;
            req.Timeout = req.ReadWriteTimeout = 15000;
            req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            using (var res = (HttpWebResponse)req.GetResponse())
            using (var input = res.GetResponseStream())
            using (var output = new MemoryStream())
            {
                if (res.StatusCode != HttpStatusCode.OK || res.ContentLength > limit)
                    throw new InvalidDataException("GitHub 返回内容异常。");
                byte[] buffer = new byte[16384];
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + count > limit) throw new InvalidDataException("更新文件过大。");
                    output.Write(buffer, 0, count);
                }
                return output.ToArray();
            }
        }

        internal static HudUpdate Parse(string text)
        {
            Match m = Regex.Match(text.Trim(), @"\A([0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}) ([a-fA-F0-9]{64})\z");
            if (!m.Success) throw new InvalidDataException("无法识别版本清单。");
            return new HudUpdate { Version = new Version(m.Groups[1].Value + ".0"), Digest = m.Groups[2].Value };
        }

        internal static HudUpdate Latest()
        {
            return Parse(Encoding.ASCII.GetString(Fetch("update.txt", 512)));
        }

        internal void Verify(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                string hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
                if (!string.Equals(hash, Digest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("下载文件与版本清单不匹配，请稍后重试。");
            }
        }

        internal string Stage(string exe)
        {
            return StageBytes(exe, Fetch("cccky-Codex-HUD.exe", 32 * 1024 * 1024));
        }

        internal string StageBytes(string exe, byte[] bytes)
        {
            Verify(bytes);
            string temp = exe + "." + Guid.NewGuid().ToString("N") + ".new";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                    stream.Write(bytes, 0, bytes.Length);
                if (AssemblyName.GetAssemblyName(temp).Version != Version)
                    throw new InvalidDataException("程序版本与清单不一致。");
                return temp;
            }
            catch { File.Delete(temp); throw; }
        }

        internal void Replace(string exe, string staged, Action restart)
        {
            if (Version <= Current) throw new InvalidOperationException("无需更新。");
            string backup = exe + "." + Guid.NewGuid().ToString("N") + ".bak";
            bool moved = false;
            try
            {
                Verify(File.ReadAllBytes(staged));
                File.Move(exe, backup);
                try
                {
                    File.Move(staged, exe);
                    moved = true;
                    restart();
                }
                catch
                {
                    if (moved) File.Move(exe, staged);
                    File.Move(backup, exe);
                    throw;
                }
            }
            finally { try { File.Delete(staged); } catch { } }
        }
    }

    public partial class HudContext
    {
        DateTime _nextCheck = DateTime.UtcNow.AddSeconds(8);
        bool _checking, _closing;
        Version _notified;

        async void CheckUpdates(bool manual)
        {
            if (_checking || _closing) return;
            _checking = true;
            _nextCheck = DateTime.UtcNow.AddHours(12);
            string label = "检查更新…";
            _bar.UpdateLabel("正在检查更新…");
            try
            {
                var release = await Task.Run(() => HudUpdate.Latest());
                if (_closing) return;
                if (release.Version <= HudUpdate.Current)
                {
                    if (manual) MessageBox.Show("当前已是最新版 V" + HudUpdate.Current.ToString(3), "检查更新");
                    return;
                }
                string version = "V" + release.Version.ToString(3);
                label = "更新至 " + version + "…";
                if (!manual && _notified == release.Version) return;
                _notified = release.Version;
                if (MessageBox.Show("发现新版本 " + version + "（当前 V" + HudUpdate.Current.ToString(3)
                    + "）。\n\n从 GitHub 的 bruceiy/cccky 下载并重启悬浮窗？\n将保留本机设置和会话记录。",
                    "cccky Codex 悬浮窗", MessageBoxButtons.YesNo, MessageBoxIcon.Information,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                manual = true;
                _bar.UpdateLabel("正在下载并校验…");
                string staged = await Task.Run(() => release.Stage(_exePath));
                if (_closing) { File.Delete(staged); return; }
                release.Replace(_exePath, staged, delegate {
                    var psi = new ProcessStartInfo(_exePath, "--after-update " + Process.GetCurrentProcess().Id);
                    psi.UseShellExecute = false;
                    if (Process.Start(psi) == null) throw new IOException("无法重启悬浮窗。");
                });
                Quit();
            }
            catch (Exception ex)
            {
                Log.Line("GitHub update: " + ex.Message);
                if (manual && !_closing) MessageBox.Show("更新未完成。请稍后重试，或从 GitHub 仓库手动下载。\n\n" + ex.Message,
                    "检查更新", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { _checking = false; if (!_closing) _bar.UpdateLabel(label); }
        }
    }
}
