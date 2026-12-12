using System.Threading;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace BasaltLauncher
{
    internal sealed class LauncherReleaseInfo
    {
        public string Tag = "";
        public string Url = "";
        public string SetupUrl = "";
        public string PortableUrl = "";
        public string ChecksumsUrl = "";
        public long SetupSize;
        public long PortableSize;
        public DateTime? PublishedAt;

        /// <summary>
        /// Release page for this tag. The page body is the changelog, so the
        /// client only needs the link and never has to store a summary.
        /// </summary>
        public string NotesUrl
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Url))
                {
                    return Url;
                }
                string tag = (Tag ?? "").Trim();
                return string.IsNullOrWhiteSpace(tag)
                    ? LauncherUpdateChecker.RepositoryUrl + "/releases"
                    : LauncherUpdateChecker.RepositoryUrl + "/releases/tag/" +
                      Uri.EscapeDataString(tag);
            }
        }

        public void FillAssetUrls()
        {
            if (string.IsNullOrWhiteSpace(Tag))
            {
                return;
            }
            string version = Tag.TrimStart('v', 'V');
            string baseUrl = LauncherUpdateChecker.RepositoryUrl + "/releases/download/" +
                Uri.EscapeDataString(Tag) + "/";
            if (string.IsNullOrWhiteSpace(SetupUrl))
            {
                SetupUrl = baseUrl + "BasaltControlPanel-Setup-" + version + ".exe";
            }
            if (string.IsNullOrWhiteSpace(PortableUrl))
            {
                PortableUrl = baseUrl + "BasaltControlPanel-" + version + "-portable.exe";
            }
            if (string.IsNullOrWhiteSpace(ChecksumsUrl))
            {
                ChecksumsUrl = baseUrl + "SHA256SUMS.txt";
            }
        }
    }

    /// <summary>
    /// Checks the public Basalt Control Panel repository for a newer release.
    /// The API is tried first; the public releases page is used when the
    /// anonymous GitHub API quota is exhausted.
    /// </summary>
    internal static class LauncherUpdateChecker
    {
        /// <summary>
        /// This is a machine-specific Ada fork of the console. The public
        /// launcher release feed ships the unmodified upstream panel, which
        /// would bring back the sm_120-only main-card rule and the upstream
        /// update link. Self-update is therefore disabled in this fork.
        /// </summary>
        internal const bool Enabled = false;

        internal const string RepositoryUrl = "https://github.com/Autoramurp/basalt-control-panel";
        private const string LatestApi = "https://api.github.com/repos/Autoramurp/basalt-control-panel/releases/latest";

        internal static string CurrentVersion
        {
            get
            {
                Version version = typeof(LauncherUpdateChecker).Assembly.GetName().Version;
                if (version == null)
                {
                    return "3.2.0";
                }
                return version.Major + "." + version.Minor + "." + Math.Max(0, version.Build);
            }
        }

        internal static LauncherReleaseInfo FetchLatestRelease(CancellationToken cancel = default(CancellationToken))
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            Exception apiError = null;
            try
            {
                string json = FetchText(LatestApi, "application/vnd.github+json", cancel);
                LauncherReleaseInfo fromApi = ParseRelease(json);
                if (fromApi != null && !string.IsNullOrWhiteSpace(fromApi.Tag))
                {
                    fromApi.FillAssetUrls();
                    return fromApi;
                }
            }
            catch (Exception ex)
            {
                cancel.ThrowIfCancellationRequested();
                apiError = ex;
            }

            try
            {
                LauncherReleaseInfo release = FetchLatestFromPage(cancel);
                if (release != null)
                {
                    release.FillAssetUrls();
                    return release;
                }
            }
            catch (Exception ex)
            {
                cancel.ThrowIfCancellationRequested();
                throw new InvalidOperationException("无法读取控制台更新信息", apiError ?? ex);
            }

            throw new InvalidOperationException("无法读取控制台更新信息", apiError);
        }

        private static LauncherReleaseInfo ParseRelease(string json)
        {
            var serializer = new JavaScriptSerializer();
            var root = serializer.DeserializeObject(json) as Dictionary<string, object>;
            if (root == null)
            {
                return null;
            }

            DateTimeOffset publishedOffset;
            DateTime? publishedAt = DateTimeOffset.TryParse(
                Convert.ToString(root.ContainsKey("published_at") ? root["published_at"] : ""),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out publishedOffset)
                ? publishedOffset.UtcDateTime
                : (DateTime?)null;

            var release = new LauncherReleaseInfo
            {
                Tag = Convert.ToString(root.ContainsKey("tag_name") ? root["tag_name"] : ""),
                Url = Convert.ToString(root.ContainsKey("html_url") ? root["html_url"] : "")
                    .Replace("\\/", "/"),
                PublishedAt = publishedAt
            };

            object assetsValue;
            if (root.TryGetValue("assets", out assetsValue))
            {
                var assets = assetsValue as object[];
                if (assets != null)
                {
                    foreach (object item in assets)
                    {
                        var asset = item as Dictionary<string, object>;
                        if (asset == null)
                        {
                            continue;
                        }
                        string name = Convert.ToString(asset.ContainsKey("name") ? asset["name"] : "");
                        string url = Convert.ToString(asset.ContainsKey("browser_download_url")
                            ? asset["browser_download_url"] : "");
                        long size;
                        long.TryParse(Convert.ToString(asset.ContainsKey("size") ? asset["size"] : "0"),
                            out size);
                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                        {
                            continue;
                        }
                        if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                        {
                            release.ChecksumsUrl = url.Replace("\\/", "/");
                        }
                        else if (name.IndexOf("Setup", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                 name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            release.SetupUrl = url.Replace("\\/", "/");
                            release.SetupSize = size;
                        }
                        else if (name.IndexOf("portable", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                 name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            release.PortableUrl = url.Replace("\\/", "/");
                            release.PortableSize = size;
                        }
                    }
                }
            }

            return release;
        }

        private static LauncherReleaseInfo FetchLatestFromPage(CancellationToken cancel)
        {
            var request = (HttpWebRequest)WebRequest.Create(RepositoryUrl + "/releases/latest");
            request.UserAgent = "Basalt-Control-Panel/" + CurrentVersion;
            request.Accept = "text/html,application/xhtml+xml";
            request.AllowAutoRedirect = true;
            request.Timeout = 8000;
            request.ReadWriteTimeout = 8000;

            cancel.ThrowIfCancellationRequested();
            using (cancel.Register(request.Abort))
            using (var response = (HttpWebResponse)request.GetResponse())
            {
                string finalUrl = response.ResponseUri == null ? "" : response.ResponseUri.AbsoluteUri;
                Match tag = Regex.Match(finalUrl, "/releases/tag/([^/?#]+)");
                if (tag.Success)
                {
                    return new LauncherReleaseInfo
                    {
                        Tag = Uri.UnescapeDataString(tag.Groups[1].Value),
                        Url = finalUrl
                    };
                }

                using (var stream = response.GetResponseStream())
                using (var reader = new System.IO.StreamReader(stream, Encoding.UTF8))
                {
                    string html = reader.ReadToEnd();
                    Match link = Regex.Match(html,
                        "href=\"/Autoramurp/basalt-control-panel/releases/tag/([^\"]+)\"",
                        RegexOptions.IgnoreCase);
                    if (link.Success)
                    {
                        string value = Uri.UnescapeDataString(link.Groups[1].Value);
                        return new LauncherReleaseInfo
                        {
                            Tag = value,
                            Url = RepositoryUrl + "/releases/tag/" + Uri.EscapeDataString(value)
                        };
                    }
                }
            }
            return null;
        }

        internal static string FetchChecksums(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return "";
            }
            return FetchText(url, "text/plain");
        }

        internal static string FindChecksum(string checksums, string fileName)
        {
            if (string.IsNullOrWhiteSpace(checksums) || string.IsNullOrWhiteSpace(fileName))
            {
                return "";
            }
            Match match = Regex.Match(checksums,
                "^([0-9a-fA-F]{64})\\s+\\*?" + Regex.Escape(fileName) + "\\s*$",
                RegexOptions.Multiline);
            return match.Success ? match.Groups[1].Value : "";
        }

        private static string FetchText(string url, string accept, CancellationToken cancel = default(CancellationToken))
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var request = (HttpWebRequest)WebRequest.Create(url);
            request.UserAgent = "Basalt-Control-Panel/" + CurrentVersion;
            request.Accept = accept;
            request.Timeout = 15000;
            request.ReadWriteTimeout = 15000;

            cancel.ThrowIfCancellationRequested();
            using (cancel.Register(request.Abort))
            using (var response = (HttpWebResponse)request.GetResponse())
            using (var stream = response.GetResponseStream())
            using (var reader = new System.IO.StreamReader(stream, Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }
    }
}


