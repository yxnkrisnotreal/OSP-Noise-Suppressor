using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

class UpdateInfo { public string Error, Tag, Url, Sha256; public bool Newer; }

// Self-update from GitHub Releases. Anonymous: one unauthenticated GET of the "latest release" JSON, no token, no account.
// The installer asset is only accepted from this repo's release downloads and must match the SHA-256 GitHub lists for it.
// shortcut: the checksum comes from the same GitHub API reply (it guards corruption and a swapped CDN file, not a hijacked repo); upgrade to a signed installer if that matters.
static class Updater
{
    public const string Current = "1.8.0";   // keep equal to Setup.Version (tests\run-tests.bat checks it)
    const string Repo = "yxnkrisnotreal/Stillvoice", UA = "Stillvoice-updater";
    public const string Api = "https://api.github.com/repos/" + Repo + "/releases/latest";
    const string Downloads = "https://github.com/" + Repo + "/releases/download/";
    const long MaxBytes = 200L << 20;
    static readonly Regex TagRe = new Regex(@"^v?(\d+\.\d+(\.\d+){0,2})\z"), DigestRe = new Regex(@"^sha256:[0-9a-fA-F]{64}$");

    static Version Parse(string tag) { Version v; Match m = tag == null ? null : TagRe.Match(tag); return m != null && m.Success && Version.TryParse(m.Groups[1].Value, out v) ? v : null; }
    public static bool IsNewer(string tag, string current) { Version a = Parse(tag), b = Parse(current); return a != null && b != null && a > b; }

    public static string UpdateDir { get { return Path.Combine(Settings.Dir, "update"); } }
    public static void Cleanup() { try { Directory.Delete(UpdateDir, true); } catch { } }   // installers left from an earlier update

    // ---- network (the only two places that touch it) ----
    public static string Http(string url)
    {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;   // TLS 1.2
        var r = (HttpWebRequest)WebRequest.Create(url); r.UserAgent = UA + "/" + Current; r.Accept = "application/vnd.github+json"; r.Timeout = r.ReadWriteTimeout = 15000;
        using (var resp = r.GetResponse()) using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8)) return sr.ReadToEnd();
    }
    class Wc : WebClient
    {
        protected override WebRequest GetWebRequest(Uri a) { var r = base.GetWebRequest(a); r.Timeout = 30000; var h = r as HttpWebRequest; if (h != null) h.ReadWriteTimeout = 30000; return r; }
    }
    public static void Fetch(string url, string path, Action<int> progress)
    {
        ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072;
        using (var wc = new Wc())
        {
            wc.Headers[HttpRequestHeader.UserAgent] = UA + "/" + Current;
            wc.DownloadProgressChanged += delegate(object s, DownloadProgressChangedEventArgs e) { progress(e.ProgressPercentage); };
            wc.DownloadFileTaskAsync(url, path).Wait();
        }
    }

    // ---- logic ----
    public static string Reason(int http, WebExceptionStatus st)
    {
        if (http == 403 || http == 429) return "GitHub is limiting requests right now. Try again later.";
        if (http == 404) return "No release was found on GitHub.";
        if (http == 0) return "Can't reach GitHub. Check your internet connection.";
        return "GitHub answered with an error (" + http + "). Try again later.";
    }
    public static string Describe(Exception e)
    {
        var a = e as AggregateException; if (a != null) e = a.GetBaseException();
        var w = e as WebException;
        if (w != null) { var h = w.Response as HttpWebResponse; return Reason(h == null ? 0 : (int)h.StatusCode, w.Status); }
        return "The update failed: " + e.Message;
    }

    static string S(object o, string k) { var d = o as Dictionary<string, object>; object v; return d != null && d.TryGetValue(k, out v) ? v as string : null; }

    // get(url) returns the JSON text or throws (WebException when offline / rate limited)
    public static UpdateInfo Check(Func<string, string> get, string current)
    {
        var u = new UpdateInfo();
        try
        {
            var d = new JavaScriptSerializer().DeserializeObject(get(Api)) as Dictionary<string, object>; object v;
            string tag = S(d, "tag_name");
            if (d == null || Parse(tag) == null || Parse(current) == null) { u.Error = "GitHub sent a reply this version does not understand."; return u; }
            u.Tag = tag;
            bool pre = d.TryGetValue("prerelease", out v) && true.Equals(v);
            u.Newer = !pre && IsNewer(tag, current);
            if (!u.Newer) return u;
            var assets = d.TryGetValue("assets", out v) ? v as object[] : null;
            if (assets != null) foreach (object a in assets)
            {
                string url = S(a, "browser_download_url"), dg = S(a, "digest");
                if (S(a, "name") == "Stillvoice-Setup-" + tag + ".exe" && url == Downloads + tag + "/Stillvoice-Setup-" + tag + ".exe" && dg != null && DigestRe.IsMatch(dg)) { u.Url = url; u.Sha256 = dg.Substring(7); break; }
            }
            if (u.Url == null) { u.Newer = false; u.Error = "Release " + tag + " has no installer that can be verified, so it was not offered."; }
        }
        catch (Exception e) { u.Error = Describe(e); }
        return u;
    }

    // fetch(url, path) saves the file; returns null on success (file verified at path), else a message (file removed)
    public static string Download(UpdateInfo u, Action<string, string> fetch, string dir, out string path)
    {
        path = Path.Combine(dir, "Stillvoice-Setup-" + u.Tag + ".exe"); string p = path;
        try
        {
            Directory.CreateDirectory(dir); File.Delete(p);
            fetch(u.Url, p);
            if (new FileInfo(p).Length > MaxBytes) { File.Delete(p); return "The download was larger than expected, so it was discarded."; }
            string hash; using (var fs = File.OpenRead(p)) using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
            if (!hash.Equals(u.Sha256, StringComparison.OrdinalIgnoreCase)) { File.Delete(p); return "The download did not match its checksum, so it was discarded. Try again."; }
            return null;
        }
        catch (Exception e) { try { File.Delete(p); } catch { } return Describe(e); }
    }

    // /S = silent, /RUN = start the app again when finished. The installer closes this app itself.
    public static Process Launch(string path) { return Process.Start(new ProcessStartInfo(path, "/S /RUN") { UseShellExecute = false }); }

    // ---- tests: --updatetest (mocked GitHub replies, no network). Returns null when all pass, else the first failure.
    static string Json(string tag, string name, string url, string digest, bool pre)
    {
        return "{\"tag_name\":\"" + tag + "\",\"prerelease\":" + (pre ? "true" : "false") + ",\"assets\":[{\"name\":\"x.zip\",\"browser_download_url\":\"https://example.org/x.zip\"},{\"name\":\"" + name + "\",\"browser_download_url\":\"" + url + "\"" + (digest == null ? "" : ",\"digest\":\"" + digest + "\"") + "}]}";
    }
    public static string SelfCheck()
    {
        string h = new string('a', 64), t = "v1.8.0", n = "Stillvoice-Setup-" + t + ".exe", good = Downloads + t + "/" + n;
        if (!IsNewer("v1.7.2", "1.7.1") || !IsNewer("1.10.0", "1.9.0") || !IsNewer("v2.0", "1.9.9")) return "version: newer not detected";
        if (IsNewer("v1.7.1", "1.7.1") || IsNewer("v1.7.0", "1.7.1") || IsNewer("v1.8.0-beta", "1.7.1") || IsNewer("junk", "1.7.1") || IsNewer(null, "1.7.1")) return "version: false positive";
        var ok = Check(delegate(string x) { return Json(t, n, good, "sha256:" + h, false); }, "1.7.1");
        if (!ok.Newer || ok.Url != good || ok.Sha256 != h || ok.Error != null) return "check: newer release not parsed";
        if (Check(delegate(string x) { return Json("v1.7.1", n, good, "sha256:" + h, false); }, "1.7.1").Newer) return "check: same version offered";
        if (Check(delegate(string x) { return Json(t, n, good, "sha256:" + h, true); }, "1.7.1").Newer) return "check: prerelease offered";
        if (Check(delegate(string x) { return Json(t, n, "https://example.org/" + n, "sha256:" + h, false); }, "1.7.1").Error == null) return "check: foreign download host accepted";
        if (Check(delegate(string x) { return Json(t, n, good, null, false); }, "1.7.1").Error == null) return "check: missing checksum accepted";
        if (Check(delegate(string x) { return Json(t, n, good, "sha256:zz", false); }, "1.7.1").Error == null) return "check: bad checksum accepted";
        if (Check(delegate(string x) { return "<html>oops"; }, "1.7.1").Error == null) return "check: junk reply accepted";
        if (Check(delegate(string x) { throw new WebException("offline", WebExceptionStatus.NameResolutionFailure); }, "1.7.1").Error != Reason(0, WebExceptionStatus.NameResolutionFailure)) return "check: offline message";
        if (Reason(403, WebExceptionStatus.ProtocolError).IndexOf("limiting") < 0 || Reason(429, WebExceptionStatus.ProtocolError).IndexOf("limiting") < 0) return "reason: rate limit message";

        string dir = Path.Combine(Path.GetTempPath(), "stillvoice-updatetest-" + Guid.NewGuid().ToString("N")), path;
        try
        {
            byte[] body = Encoding.ASCII.GetBytes("MZ pretend installer"); string sha;
            using (var s = SHA256.Create()) sha = BitConverter.ToString(s.ComputeHash(body)).Replace("-", "");
            var info = new UpdateInfo { Tag = t, Url = good, Sha256 = sha.ToLowerInvariant(), Newer = true };
            if (Download(info, delegate(string u2, string p) { File.WriteAllBytes(p, body); }, dir, out path) != null || !File.Exists(path)) return "download: good file rejected";
            info.Sha256 = h;
            if (Download(info, delegate(string u2, string p) { File.WriteAllBytes(p, body); }, dir, out path) == null || File.Exists(path)) return "download: wrong checksum accepted";
            if (Download(info, delegate(string u2, string p) { throw new WebException("cut", WebExceptionStatus.ConnectionClosed); }, dir, out path) == null || File.Exists(path)) return "download: failed fetch not handled";
            return null;
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
