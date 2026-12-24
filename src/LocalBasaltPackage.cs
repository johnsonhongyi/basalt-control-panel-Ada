using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace BasaltLauncher
{
    /// <summary>
    /// A downloaded official Basalt ZIP that has not been extracted yet. The
    /// wizard accepts it in-place, so users do not have to unpack the archive
    /// by hand before choosing the folder.
    /// </summary>
    internal sealed class LocalBasaltPackage
    {
        private const string EngineSuffix = "bin/basalt.exe";

        internal readonly string ZipPath;
        internal readonly string RootPrefix;
        internal readonly string FileName;

        private LocalBasaltPackage(string zipPath, string rootPrefix)
        {
            ZipPath = zipPath;
            RootPrefix = rootPrefix ?? "";
            FileName = Path.GetFileName(zipPath);
        }

        internal static LocalBasaltPackage Find(string selected)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(selected)) return null;
                string full = Path.GetFullPath(selected.Trim());
                if (File.Exists(full))
                {
                    return IsZip(full) ? Inspect(full) : null;
                }
                if (!Directory.Exists(full)) return null;

                var candidates = new List<string>();
                AddZips(full, candidates);
                foreach (string child in Directory.GetDirectories(full))
                {
                    AddZips(child, candidates);
                }

                LocalBasaltPackage best = null;
                long bestTime = long.MinValue;
                for (int i = 0; i < candidates.Count; i++)
                {
                    LocalBasaltPackage package = Inspect(candidates[i]);
                    if (package == null) continue;
                    long time = 0;
                    try { time = File.GetLastWriteTimeUtc(candidates[i]).Ticks; }
                    catch { }
                    if (best == null || time > bestTime)
                    {
                        best = package;
                        bestTime = time;
                    }
                }
                return best;
            }
            catch
            {
                return null;
            }
        }

        internal string Destination(string selected)
        {
            string target;
            if (File.Exists(selected))
            {
                target = Path.GetDirectoryName(Path.GetFullPath(selected));
            }
            else
            {
                target = Path.GetFullPath(selected);
            }
            if (string.IsNullOrWhiteSpace(target))
            {
                throw new InvalidDataException("无法确定压缩包的解压目录。");
            }

            return target;
        }

        internal string Extract(string destination)
        {
            Directory.CreateDirectory(destination);
            string staging = Path.Combine(destination, ".basalt-import-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            try
            {
                BasaltUpdater.ExtractZipSafely(ZipPath, staging);
                string root = Path.Combine(staging, RootPrefix.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(Path.Combine(root, "bin", "basalt.exe")) ||
                    !Directory.Exists(Path.Combine(root, "serve")) ||
                    !RuntimeEnvironment.HasDependencyManifest(root))
                {
                    throw new InvalidDataException(
                        "压缩包缺少 bin\\basalt.exe、serve 或依赖清单" +
                        "（requirements.txt / pyproject.toml）。");
                }

                string name = RootPrefix.Length == 0
                    ? Path.GetFileNameWithoutExtension(ZipPath)
                    : Path.GetFileName(root);
                if (string.IsNullOrWhiteSpace(name)) name = "Basalt";
                string target = Path.Combine(destination, name);
                int suffix = 2;
                while (Directory.Exists(target) || File.Exists(target))
                {
                    target = Path.Combine(destination, name + "-" + suffix++);
                }
                Directory.Move(root, target);
                return target;
            }
            finally
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
        }

        private static void AddZips(string folder, List<string> result)
        {
            try
            {
                foreach (string file in Directory.GetFiles(folder, "*.zip",
                    SearchOption.TopDirectoryOnly))
                {
                    result.Add(file);
                }
            }
            catch
            {
            }
        }

        private static bool IsZip(string path)
        {
            return string.Equals(Path.GetExtension(path), ".zip",
                StringComparison.OrdinalIgnoreCase);
        }

        private static LocalBasaltPackage Inspect(string zipPath)
        {
            try
            {
                using (ZipArchive archive = ZipFile.OpenRead(zipPath))
                {
                    string engine = null;
                    int bestDepth = int.MaxValue;
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string name = Normalize(entry.FullName);
                        if (!name.EndsWith("/" + EngineSuffix, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(name, EngineSuffix, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        int depth = 0;
                        for (int i = 0; i < name.Length; i++)
                        {
                            if (name[i] == '/') depth++;
                        }
                        if (depth < bestDepth)
                        {
                            bestDepth = depth;
                            engine = name;
                        }
                    }
                    if (string.IsNullOrWhiteSpace(engine)) return null;

                    string prefix = engine.Substring(0,
                        engine.Length - EngineSuffix.Length).TrimEnd('/');
                    bool hasServe = false;
                    bool hasRequirements = false;
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string name = Normalize(entry.FullName);
                        string serve = string.IsNullOrWhiteSpace(prefix)
                            ? "serve/" : prefix + "/serve/";
                        if (name.StartsWith(serve, StringComparison.OrdinalIgnoreCase))
                            hasServe = true;
                        // v0.10.0 ships pyproject.toml (+ uv.lock) instead of
                        // requirements.txt; either manifest makes the package
                        // usable.
                        if (string.Equals(name,
                                string.IsNullOrWhiteSpace(prefix)
                                    ? "requirements.txt" : prefix + "/requirements.txt",
                                StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(name,
                                string.IsNullOrWhiteSpace(prefix)
                                    ? "pyproject.toml" : prefix + "/pyproject.toml",
                                StringComparison.OrdinalIgnoreCase))
                            hasRequirements = true;
                    }
                    if (!hasServe || !hasRequirements) return null;
                    return new LocalBasaltPackage(zipPath, prefix);
                }
            }
            catch
            {
                return null;
            }
        }

        private static string Normalize(string name)
        {
            string value = (name ?? "").Replace('\\', '/');
            while (value.StartsWith("./", StringComparison.Ordinal))
            {
                value = value.Substring(2);
            }
            return value.TrimStart('/');
        }
    }
}
