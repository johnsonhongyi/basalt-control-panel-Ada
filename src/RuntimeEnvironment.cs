using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace BasaltLauncher
{
    internal sealed class RuntimeEnvironmentStatus
    {
        internal bool RootExists;
        internal bool HasEngine;
        internal bool HasServe;
        internal bool HasRequirements;
        internal bool HasPython;
        internal bool PythonManaged;
        internal bool PythonProbed;
        internal bool PythonCompatible;
        internal bool CudaReady;
        internal bool EngineReady;
        internal string PythonVersion = "";
        internal string Note = "";
    }

    internal sealed class CudaLoadResult
    {
        internal bool Ready;
        internal string Detail = "";
        internal readonly List<string> Files = new List<string>();
        internal bool ReusedToolkit;
    }

    internal static class RuntimeEnvironment
    {
        internal const string UvVersion = "0.9.18";
        internal const string CudaRuntimeVersion = "13.0.96";
        internal const string CublasVersion = "13.0.2.14";

        private const string UvFileName = "uv-0.9.18-py3-none-win_amd64.whl";
        private const string UvWheelUrl =
            "https://files.pythonhosted.org/packages/11/0b/50e13ebc1eedb36d88524b7740f78351be33213073e3faf81ac8925d0c6e/" +
            "uv-0.9.18-py3-none-win_amd64.whl";
        private const string UvWheelRelative =
            "packages/11/0b/50e13ebc1eedb36d88524b7740f78351be33213073e3faf81ac8925d0c6e/" +
            "uv-0.9.18-py3-none-win_amd64.whl";
        private const string UvWheelHash =
            "c82b0e2e36b33e2146fba5f0ae6906b9679b3b5fe6a712e5d624e45e441e58e9";

        private const int VcRedistMinimumMinor = 44;

        internal static string Hash(string path)
        {
            using (var input = File.OpenRead(path))
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }

        internal static string HashText(string text)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(new UTF8Encoding(false).GetBytes(text)))
                    .Replace("-", "").ToLowerInvariant();
        }

        internal static string RuntimeRoot(string root)
        {
            return Path.Combine(root, ".basalt-runtime");
        }

        // -----------------------------------------------------------------
        // Scratch space
        // -----------------------------------------------------------------

        /// <summary>
        /// Some machines point TEMP at a RAM disk that rejects writes (this
        /// build's reference machine uses G:\Temp). The console writes the LAN
        /// key file, the update staging folder and its probe scripts through
        /// Path.GetTempPath(), so a read-only TEMP breaks downloads and CUDA
        /// checks with confusing access-denied errors. Redirect the process
        /// (and every child it starts) to a writable folder once at startup.
        /// </summary>
        internal static string EnsureWritableTemp()
        {
            string current = "";
            try { current = Path.GetTempPath(); } catch { }
            if (IsWritableDirectory(current))
            {
                return current.TrimEnd('\\');
            }
            foreach (string candidate in TempCandidates())
            {
                try
                {
                    Directory.CreateDirectory(candidate);
                }
                catch
                {
                    continue;
                }
                if (!IsWritableDirectory(candidate)) continue;
                try
                {
                    Environment.SetEnvironmentVariable("TEMP", candidate);
                    Environment.SetEnvironmentVariable("TMP", candidate);
                }
                catch
                {
                }
                DiagnosticsLog.Warn(DiagnosticsArea.Startup, "临时目录", "系统 TEMP 不可写",
                    "已改用可写目录", candidate);
                return candidate;
            }
            return current;
        }

        private static IEnumerable<string> TempCandidates()
        {
            string local = "";
            try
            {
                local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            }
            catch
            {
            }
            if (!string.IsNullOrWhiteSpace(local))
            {
                yield return Path.Combine(local, "Basalt", "tmp");
            }
            string launcher = AppDomain.CurrentDomain.BaseDirectory;
            if (!string.IsNullOrWhiteSpace(launcher))
            {
                yield return Path.Combine(launcher, "tmp");
            }
        }

        /// <summary>True when a real file can be created and removed here.</summary>
        internal static bool IsWritableDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return false;
            }
            string probe = Path.Combine(directory,
                "basalt-write-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(probe, FileMode.CreateNew,
                           FileAccess.Write, FileShare.None))
                {
                    stream.WriteByte(0);
                }
                File.Delete(probe);
                return true;
            }
            catch
            {
                try { if (File.Exists(probe)) File.Delete(probe); }
                catch { }
                return false;
            }
        }

        /// <summary>
        /// Scratch folder handed to the server. The engine and the Python
        /// side both create temp files while loading a 35B pack, so the child
        /// must inherit a writable TEMP even when the system one is not.
        /// </summary>
        internal static string ScratchForRoot(string root)
        {
            if (!string.IsNullOrWhiteSpace(root))
            {
                string local = Path.Combine(root, ".tmp");
                try
                {
                    Directory.CreateDirectory(local);
                    if (IsWritableDirectory(local)) return local;
                }
                catch
                {
                }
            }
            return EnsureWritableTemp();
        }

        internal static string ManagedDirectory(string root, string requirements)
        {
            // The key is the manifest identity, not a file path: a v0.10.0
            // package ships pyproject.toml + uv.lock instead of
            // requirements.txt, and hashing the manifest content keeps the
            // same engine on the same runtime directory across both layouts.
            string package = string.IsNullOrWhiteSpace(requirements)
                ? root : Path.GetDirectoryName(requirements);
            string key = ManifestKey(package);
            if (string.IsNullOrEmpty(key)) key = HashText("");
            string prefix = "v1-" + key.Substring(0, 16);
            string selector = Path.Combine(root, Selector);
            if (File.Exists(selector))
            {
                string name = File.ReadAllText(selector).Trim();

                Guid id;
                if (name.StartsWith(prefix + "-", StringComparison.Ordinal) &&
                    Guid.TryParseExact(name.Substring(prefix.Length + 1), "N", out id))
                    return Path.Combine(RuntimeRoot(root), name);
            }
            return Path.Combine(RuntimeRoot(root), prefix);
        }

        internal const string Selector = ".basalt-python";

        internal static string Selection(string python)
        {
            return Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(python)));
        }

        private static string RequirementsPath(string package)
        {
            return Path.Combine(package, "requirements.txt");
        }

        // -----------------------------------------------------------------
        // Dependency manifests. v0.7.x shipped a requirements.txt; v0.10.0
        // switched to pyproject.toml + uv.lock. Everything that used to look
        // for requirements.txt now goes through these helpers so both the
        // old and the new package install the same way.
        // -----------------------------------------------------------------

        /// <summary>
        /// Finds the dependency manifest of a package directory: either a
        /// requirements.txt or a pyproject.toml (optionally paired with a
        /// uv.lock). Returns the manifest path, or null when the directory
        /// carries neither. A pyproject.toml wins over a requirements.txt when
        /// both exist, because the synthesised requirements.txt that
        /// PrepareForUpdate writes into the package directory must never
        /// shadow the release's real manifest on a repeated update.
        /// </summary>
        internal static string FindDependencyManifest(string package)
        {
            if (string.IsNullOrWhiteSpace(package)) return null;
            try
            {
                string pyproject = Path.Combine(package, "pyproject.toml");
                if (File.Exists(pyproject)) return pyproject;
                string requirements = Path.Combine(package, "requirements.txt");
                if (File.Exists(requirements)) return requirements;
            }
            catch
            {
            }
            return null;
        }

        /// <summary>
        /// True when the directory carries any dependency manifest.
        /// </summary>
        internal static bool HasDependencyManifest(string package)
        {
            return FindDependencyManifest(package) != null;
        }

        /// <summary>
        /// Returns the requirements lines that describe the package's Python
        /// dependencies. A requirements.txt yields its own lines; a
        /// pyproject.toml + uv.lock pair is synthesised into the classic
        /// "name==version" form from the lock's pinned entries, because that
        /// is the exact format the installer and the import probe consume.
        /// Returns null when no manifest exists.
        /// </summary>
        internal static List<string> DependencyLines(string package)
        {
            if (string.IsNullOrWhiteSpace(package)) return null;
            try
            {
                string requirements = Path.Combine(package, "requirements.txt");
                if (File.Exists(requirements))
                {
                    return ReadLines(requirements);
                }
                string pyproject = Path.Combine(package, "pyproject.toml");
                if (!File.Exists(pyproject)) return null;
                // The pyproject [project] dependencies array is the service's
                // own dependency set — the exact equivalent of the v0.7.x
                // requirements.txt. The uv.lock also pins test-group and
                // transitive packages, which the server does not need, so it
                // is only a fallback for a pyproject without a dependencies
                // array.
                var lines = PyprojectDependencies(pyproject);
                if (lines.Count == 0)
                {
                    string lockPath = Path.Combine(package, "uv.lock");
                    if (File.Exists(lockPath)) lines.AddRange(LockFilePins(lockPath));
                }
                return lines;
            }
            catch
            {
                return null;
            }
        }

        private static List<string> ReadLines(string path)
        {
            var lines = new List<string>();
            foreach (string raw in File.ReadAllLines(path))
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                lines.Add(line);
            }
            return lines;
        }

        // Parses the uv.lock "name = ..." / "version = ..." pairs into the
        // "name==version" form. The lock is TOML, but the two fields we need
        // are plain key/value lines inside [[package]] blocks, so a small
        // line parser is exact enough and avoids a TOML dependency.
        private static List<string> LockFilePins(string lockPath)
        {
            var result = new List<string>();
            string name = null;
            try
            {
                foreach (string raw in File.ReadAllLines(lockPath))
                {
                    string line = (raw ?? "").Trim();
                    if (line.StartsWith("[[package]]", StringComparison.Ordinal))
                    {
                        name = null;
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim().Trim('"');
                    if (string.Equals(key, "name", StringComparison.Ordinal))
                    {
                        name = value;
                    }
                    else if (string.Equals(key, "version", StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(name))
                    {
                        result.Add(name + "==" + value);
                        name = null;
                    }
                }
            }
            catch
            {
            }
            return result;
        }

        // Fallback for a pyproject.toml without a lock: the [project]
        // dependencies array. Entries are quoted strings like "numpy==2.5.3".
        private static List<string> PyprojectDependencies(string pyproject)
        {
            var result = new List<string>();
            try
            {
                string[] lines = File.ReadAllLines(pyproject);
                bool inDependencies = false;
                foreach (string raw in lines)
                {
                    string line = (raw ?? "").Trim();
                    if (line.StartsWith("dependencies", StringComparison.Ordinal) &&
                        line.IndexOf('[') >= 0)
                    {
                        inDependencies = true;
                        continue;
                    }
                    if (!inDependencies) continue;
                    if (line.Length == 0) continue;
                    if (line[0] == ']' || line.StartsWith("[", StringComparison.Ordinal))
                    {
                        inDependencies = false;
                        continue;
                    }
                    int open = line.IndexOf('"');
                    int close = open >= 0 ? line.IndexOf('"', open + 1) : -1;
                    if (open >= 0 && close > open)
                    {
                        string dep = line.Substring(open + 1, close - open - 1).Trim();
                        if (dep.Length > 0) result.Add(dep);
                    }
                }
            }
            catch
            {
            }
            return result;
        }

        private const string SyntheticManifestHeader =
            "# Synthesised from the release dependency manifest";

        /// <summary>
        /// Writes the package's dependency lines to a requirements.txt-style
        /// file inside <paramref name="directory"/> and returns its path. The
        /// update pipeline calls this on the staging extract directory so the
        /// existing installer (uv pip install -r) and the import probe both
        /// find a requirements.txt, regardless of which manifest the release
        /// shipped. Returns null when the package has no manifest at all.
        /// </summary>
        internal static string WriteDependencyManifest(string package, string directory)
        {
            List<string> lines = DependencyLines(package);
            if (lines == null) return null;
            try
            {
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "requirements.txt");
                var output = new StringBuilder();
                output.AppendLine(SyntheticManifestHeader +
                    " (pyproject.toml / uv.lock or requirements.txt).");
                foreach (string line in lines) output.AppendLine(line);
                File.WriteAllText(path, output.ToString(), new UTF8Encoding(false));
                return path;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// A stable identity for a package's dependency manifest. Two
        /// packages with the same manifest share the same runtime directory;
        /// a different manifest gets a new one. The value is hashed so the
        /// directory name stays short.
        ///
        /// Backward compatibility: a v0.7.x environment was keyed on the raw
        /// content hash of requirements.txt (the old ManagedDirectory did
        /// Hash(requirements)). To keep pointing at that existing directory,
        /// a native requirements.txt layout reproduces exactly that hash. A
        /// pyproject.toml layout (v0.10.0) and any requirements.txt
        /// synthesised from it are keyed on the normalised dependency lines.
        /// </summary>
        internal static string ManifestKey(string package)
        {
            if (string.IsNullOrWhiteSpace(package)) return "";
            try
            {
                string requirements = Path.Combine(package, "requirements.txt");
                if (File.Exists(requirements) && !IsSyntheticManifest(requirements))
                {
                    return Hash(requirements);
                }
            }
            catch
            {
            }
            List<string> lines = DependencyLines(package);
            if (lines == null) return "";
            var joined = new StringBuilder();
            foreach (string line in lines) joined.Append(line).Append('\n');
            return HashText(joined.ToString());
        }

        private static bool IsSyntheticManifest(string path)
        {
            using (var reader = new StreamReader(path, Encoding.UTF8))
            {
                string first = reader.ReadLine();
                return first != null && first.StartsWith(SyntheticManifestHeader, StringComparison.Ordinal);
            }
        }

        private static string ManagedPython(string env)
        {
            return Path.Combine(env, "Scripts", "python.exe");
        }

        /// <summary>
        /// Fast lookup used by the service start path. A managed environment
        /// must have its venv marker, interpreter and ready marker; a
        /// half-installed folder never counts as ready.
        /// </summary>
        internal static string Python(string root)
        {
            try
            {
                string manifest = FindDependencyManifest(root);
                if (manifest != null && (!File.Exists(Path.Combine(root, Selector)) ||
                    File.ReadAllText(Path.Combine(root, Selector)).Trim() != ".venv"))
                {
                    string managed = ManagedDirectory(root, manifest);
                    string managedPython = ManagedPython(managed);
                    if (File.Exists(Path.Combine(managed, "ready")) &&
                        File.Exists(managedPython) &&
                        File.Exists(Path.Combine(managed, "pyvenv.cfg")))
                        return managedPython;
                }
            }
            catch
            {
                // An unreadable manifest or a locked runtime folder
                // must not crash the UI; fall through to the visible .venv.
            }
            string venv = Path.Combine(root, ".venv", "Scripts", "python.exe");
            if (File.Exists(venv) && File.Exists(Path.Combine(root, ".venv", "pyvenv.cfg"))) return venv;
            return null;
        }

        internal static string EnsureModelsFolder(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }
            string lower = Path.Combine(root, "models");
            string upper = Path.Combine(root, "Models");
            try
            {
                if (Directory.Exists(upper))
                {
                    return upper;
                }
                if (!Directory.Exists(lower))
                {
                    Directory.CreateDirectory(lower);
                }
                return lower;
            }
            catch
            {
                return lower;
            }
        }

        /// <summary>
        /// Adds the CUDA runtime and cuBLAS folders to a child process PATH.
        /// Both the Basalt-managed wheels and a system CUDA Toolkit are
        /// considered, because either can satisfy the engine.
        /// </summary>
        internal static void SetLibraryPath(ProcessStartInfo psi, string python)
        {
            if (psi == null) return;
            // A stale PYTHONHOME/PYTHONPATH from another tool would make the
            // bundled interpreter look at the wrong standard library.
            try
            {
                psi.EnvironmentVariables.Remove("PYTHONHOME");
                psi.EnvironmentVariables.Remove("PYTHONPATH");
            }
            catch
            {
            }
            var dirs = LibraryDirectories(python);
            if (dirs.Count == 0) return;
            string existing = "";
            try
            {
                existing = psi.EnvironmentVariables["PATH"] ?? "";
            }
            catch
            {
            }
            psi.EnvironmentVariables["PATH"] = string.Join(";", dirs.ToArray()) +
                (existing.Length == 0 ? "" : ";" + existing);
        }

        // -----------------------------------------------------------------
        // Inspect
        // -----------------------------------------------------------------
        internal static RuntimeEnvironmentStatus Inspect(string root, string package, bool deep)
        {
            var status = new RuntimeEnvironmentStatus();
            if (string.IsNullOrWhiteSpace(root)) return status;
            try
            {
                status.RootExists = Directory.Exists(root);
                status.HasEngine = File.Exists(Path.Combine(root, "bin", "basalt.exe"));
                status.HasServe = Directory.Exists(Path.Combine(root, "serve"));
                status.HasRequirements = HasDependencyManifest(
                    string.IsNullOrWhiteSpace(package) ? root : package);
                string python = Python(root);
                status.HasPython = !string.IsNullOrWhiteSpace(python) && File.Exists(python);
                if (!status.HasPython) return status;
                status.PythonManaged = python.IndexOf(".basalt-runtime",
                    StringComparison.OrdinalIgnoreCase) >= 0;
                if (!deep) return status;
                string version;
                bool compatible;
                string detail;
                if (ProbeInterpreter(python, root, out version, out compatible, out detail))
                {
                    status.PythonProbed = true;
                    status.PythonCompatible = compatible;
                    status.PythonVersion = version;
                    if (!compatible)
                    {
                        status.Note = "现有 Python " + version + " 与 Basalt 需要的 3.12 或更高版本 x64 不一致。";
                        return status;
                    }
                    string probe;
                    bool modules = ProbeModules(python, root, root, out probe);
                    CudaLoadResult cuda = modules ? CheckCuda(python, root) : null;
                    status.CudaReady = cuda != null && cuda.Ready;
                    if (!modules)
                    {
                        status.Note = "Python 依赖缺失或版本不匹配，请修复环境。";
                    }
                    else if (!status.CudaReady)
                    {
                        status.Note = "CUDA 运行库不可用，请修复环境。";
                    }
                    else
                    {
                        EngineRuntimeCheck.Verify(root, python);
                        status.EngineReady = true;
                    }
                }
                else
                {
                    status.Note = string.IsNullOrWhiteSpace(detail)
                        ? "Python 环境缺少必要文件，需要修复。"
                        : detail;
                }
            }
            catch (Exception ex)
            {
                status.Note = ex.Message;
            }
            return status;
        }

        // -----------------------------------------------------------------
        // Prepare
        // -----------------------------------------------------------------
        internal static string Prepare(string root, string package, Action<SetupProgressUpdate> progress)
        {
            return Prepare(root, package, progress, CancellationToken.None);
        }

        internal static string Prepare(string root, string package, Action<SetupProgressUpdate> progress,
            CancellationToken cancel)
        {
            return PrepareForUpdate(root, package, progress, cancel, null);
        }

        internal static string PrepareForUpdate(string root, string package, Action<SetupProgressUpdate> progress,
            CancellationToken cancel, BasaltPreparedUpdate update)
        {
            cancel.ThrowIfCancellationRequested();
            if (!Environment.Is64BitOperatingSystem)
            {
                throw new SetupException(InstallFailureKind.Unsupported, SetupStage.Check,
                    "需要 Windows x64。", null);
            }
            if (string.IsNullOrWhiteSpace(root))
            {
                throw new SetupException(InstallFailureKind.MissingFiles, SetupStage.Check,
                    "没有选择安装目录。", null);
            }
            string packageRoot = string.IsNullOrWhiteSpace(package) ? root : package;
            // v0.7.x ships requirements.txt; v0.10.0 ships pyproject.toml +
            // uv.lock. FindDependencyManifest prefers pyproject.toml, so a
            // requirements.txt synthesised by an earlier update never shadows
            // the release's real manifest. When the new layout is detected,
            // materialise the classic requirements.txt the installer and the
            // import probe consume; manifestPath keeps the package directory
            // so the environment key is derived from the real manifest and
            // stays stable across repeated updates of the same release.
            string manifestPath = FindDependencyManifest(packageRoot);
            string requirements = manifestPath;
            if (requirements == null)
            {
                throw new SetupException(InstallFailureKind.MissingFiles, SetupStage.Check,
                    "更新包目录缺少依赖清单（requirements.txt 或 pyproject.toml），" +
                    "无法创建 Python 环境：" + packageRoot, null, packageRoot, null, 0, 0);
            }
            if (!string.Equals(Path.GetFileName(requirements), "requirements.txt",
                    StringComparison.OrdinalIgnoreCase))
            {
                string synthesised = WriteDependencyManifest(packageRoot, packageRoot);
                if (synthesised != null) requirements = synthesised;
                manifestPath = packageRoot;
            }

            EnsureWritable(root);
            string home = RuntimeRoot(root);
            Directory.CreateDirectory(home);
            FileStream installLock = null;
            try
            {
                installLock = new FileStream(Path.Combine(home, "install.lock"),
                    FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            }
            catch (Exception ex)
            {
                throw new SetupException(InstallFailureKind.InstallLocked, SetupStage.Check,
                    "另一个安装进程正在使用该目录。", ex, ex.ToString(), null, 0, 0);
            }
            try
            {
                return PrepareLocked(root, requirements, manifestPath, home, progress, cancel, update);
            }
            finally
            {
                try { installLock.Dispose(); } catch { }
            }
        }

        private static string PrepareLocked(string root, string requirements, string manifestPath,
            string home, Action<SetupProgressUpdate> progress, CancellationToken cancel,
            BasaltPreparedUpdate update, bool forceManaged = false)
        {
            cancel.ThrowIfCancellationRequested();
            // The environment key must be derived from the real manifest
            // (pyproject.toml for v0.10.0), never from a synthesised
            // requirements.txt: the latter only exists while this update runs,
            // so keying on it would mint a fresh environment on every retry.
            string keyDirectory = string.IsNullOrWhiteSpace(manifestPath)
                ? Path.GetDirectoryName(requirements) : manifestPath;
            string env = ManagedDirectory(root, keyDirectory);
            string key = ManifestKey(keyDirectory);
            if (string.IsNullOrEmpty(key)) key = HashText("");
            string probeRoot = Path.GetDirectoryName(requirements);
            if (string.IsNullOrWhiteSpace(probeRoot)) probeRoot = root;
            string operation = "安装 Basalt 环境";
            string operationId = DiagnosticsLog.BeginOperation(DiagnosticsArea.Environment, operation,
                "root=" + root + Environment.NewLine + "requirements=" + requirements);
            Step(progress, 1, "正在检查安装目录和已有 Python、CUDA 环境", 0.05);

            try
            {
                ReportEnvironmentNotes();

                bool staged = !string.Equals(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(probeRoot).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
                string managedPython = ManagedPython(env);
                bool managedReusable = !forceManaged && (!staged || File.Exists(Path.Combine(env, "ready"))) &&
                    CanReuse(managedPython, probeRoot, root);
                string userVenv = Path.Combine(root, ".venv", "Scripts", "python.exe");
                bool venvReusable = !forceManaged && !managedReusable && CanReuse(userVenv, probeRoot, root);
                bool pythonReused = managedReusable || venvReusable;
                string python = managedReusable ? managedPython : (venvReusable ? userVenv : null);
                // Rebuild side by side. Moving a populated venv can invalidate absolute paths.
                if (!pythonReused && (staged || forceManaged || Directory.Exists(env)))
                    env = Path.Combine(home, "v1-" + key.Substring(0, 16) +
                        "-" + Guid.NewGuid().ToString("N"));
                if (staged && !pythonReused && update != null)
                {
                    update.TrackRuntime(root, env);
                }
                Step(progress, 1, "已检查 Python 依赖版本和 CUDA 运行库", 1,
                    pythonReused ? "将复用兼容环境" : "将创建独立环境，保留原环境");

                // ---- Step 2: VC++ -------------------------------------------
                Step(progress, 2, "正在检查 VC++ 运行库", 0.05);
                cancel.ThrowIfCancellationRequested();
                if (VisualCppInstalled())
                {
                    Step(progress, 2, "VC++ 运行库已就绪", 1, "VC++ 运行库已就绪");
                }
                else
                {
                    EnsureVisualCpp(root, progress, cancel);
                    Step(progress, 2, "VC++ 运行库已就绪", 1, "VC++ 运行库已安装");
                }

                // ---- Step 3: uv tool ----------------------------------------
                Step(progress, 3, "正在检查环境安装工具（uv）", 0.1);
                cancel.ThrowIfCancellationRequested();
                string uvExe = null;
                if (!pythonReused)
                {
                    bool uvCached;
                    uvExe = FindCachedUv(out uvCached);
                    if (!uvCached) uvExe = InstallUv(progress, operationId, cancel);
                }
                Step(progress, 3, pythonReused ? "已有环境无需安装工具" : "安装工具已就绪", 1);

                // ---- Step 4: Python -----------------------------------------
                if (pythonReused)
                {
                    Step(progress, 4, "已复用现有 Python 环境", 1);
                }
                else
                {
                    python = CreatePythonEnvironment(uvExe, env, home, root, progress, cancel, forceManaged);
                }

                string installedVersion;
                bool installedCompatible;
                string interpreterDetail;
                if (!ProbeInterpreter(python, root, out installedVersion, out installedCompatible,
                        out interpreterDetail) || !installedCompatible)
                {
                    throw new SetupException(InstallFailureKind.CorruptEnvironment,
                        SetupStage.Python,
                        "Python 解释器不可用：" + interpreterDetail, null, interpreterDetail, null, 0, 0);
                }

                // ---- Step 5: service dependencies --------------------------
                if (pythonReused)
                {
                    Step(progress, 5, "已复用现有 Python 依赖", 1, "Python 依赖已就绪");
                }
                else
                {
                    try
                    {
                        InstallRequirements(uvExe, python, root, requirements, progress, operationId, cancel);
                    }
                    catch (SetupException failure)
                    {
                        if (forceManaged || installedVersion.StartsWith("3.13.", StringComparison.Ordinal) ||
                            failure.Kind != InstallFailureKind.ProcessExit ||
                            IsTruthy(Environment.GetEnvironmentVariable("UV_OFFLINE")) ||
                            IsTruthy(Environment.GetEnvironmentVariable("UV_NO_INDEX")) ||
                            string.Equals(Environment.GetEnvironmentVariable("UV_PYTHON_DOWNLOADS"), "never",
                                StringComparison.OrdinalIgnoreCase)) throw;
                        DiagnosticsLog.Warn(DiagnosticsArea.Environment, operation, "服务依赖",
                            "系统 Python " + installedVersion + " 安装依赖失败，改用托管 Python 3.13", failure.Message);
                        DiagnosticsLog.EndOperation(operationId, false, operation);
                        DeleteDirectoryQuiet(env);
                        return PrepareLocked(root, requirements, manifestPath, home,
                            progress, cancel, update, true);
                    }
                }

                // ---- Step 6: CUDA runtime + cuBLAS -------------------------
                CudaLoadResult cuda = CheckCuda(python, root);
                if (cuda.Ready)
                {
                    Step(progress, 6, "已复用 CUDA 运行库", 1,
                        cuda.ReusedToolkit ? "已复用本机 CUDA 运行库" : "已复用 CUDA 运行库");
                }
                else
                {
                    if (pythonReused)
                        throw new SetupException(InstallFailureKind.CudaLoad, SetupStage.Cuda,
                            "运行库状态已变化，请重试修复：" + cuda.Detail, null);
                    InstallCuda(uvExe, python, root, progress, operationId, cancel);
                    cuda = CheckCuda(python, root);
                    if (!cuda.Ready)
                    {
                        throw new SetupException(InstallFailureKind.CudaLoad,
                            SetupStage.Cuda,
                            "CUDA 运行库安装后仍无法加载：" + cuda.Detail, null, cuda.Detail, null,
                            0, 0);
                    }
                    Step(progress, 6, "CUDA 运行库已就绪", 1, "CUDA 运行库已就绪");
                }

                // ---- Step 7: verification ----------------------------------
                Step(progress, 7, "正在验证 Python 解释器", 0.15, null, "Python " + installedVersion);
                cancel.ThrowIfCancellationRequested();
                Step(progress, 7, "正在验证 Python 解释器", 0.4, null, "Python " + installedVersion);
                string probeText;
                if (!ProbeModules(python, probeRoot, probeRoot, out probeText))
                {
                    throw new SetupException(InstallFailureKind.ImportValidation,
                        SetupStage.Verify,
                        "Python 导入验证失败：" + Tail(probeText, 900), null, probeText, null, 0, 0);
                }
                Step(progress, 7, "正在检查服务依赖", 0.7, null, "serve.server 可导入");
                Step(progress, 7, "正在检查 CUDA 库能否加载", 0.9, null, "cudart / cuBLAS");
                if (!cuda.Ready)
                {
                    throw new SetupException(InstallFailureKind.CudaLoad, SetupStage.Verify,
                        "CUDA 库无法加载：" + cuda.Detail, null, cuda.Detail, null, 0, 0);
                }

                Step(progress, 7, "正在验证引擎能否启动", 0.96, null, "basalt.exe --version");
                cancel.ThrowIfCancellationRequested();
                using (var check = new EngineRuntimeCheck(probeRoot))
                {
                    check.Validate(python, !staged);
                    cancel.ThrowIfCancellationRequested();
                    SaveEnvironment(root, env, python, requirements, installedVersion, uvExe, cuda,
                        pythonReused, venvReusable, staged, managedReusable, progress);
                    check.Commit();
                }

                Step(progress, 8, "Python、CUDA 和引擎已就绪", 1, "引擎启动验证通过");
                DiagnosticsLog.Info(DiagnosticsArea.Environment, operation, "完成",
                    "Python " + installedVersion + " · CUDA " +
                    (cuda.ReusedToolkit ? "本机运行库" : "Basalt 运行库") + " · python=" + python);
                DiagnosticsLog.EndOperation(operationId, true, operation);
                return python;
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Error(DiagnosticsArea.Environment, operation, "安装环境",
                    "环境配置失败", ex, null, null, null, operationId);
                DiagnosticsLog.EndOperation(operationId, false, operation);
                throw;
            }
        }

        private static void SaveEnvironment(string root, string env, string python, string requirements,
            string installedVersion, string uvExe, CudaLoadResult cuda, bool pythonReused, bool venvReusable,
            bool staged, bool managedReusable, Action<SetupProgressUpdate> progress)
        {
            Step(progress, 8, "正在保存环境状态", 0.5);
            if (!pythonReused)
                WriteState(env, requirements, installedVersion, uvExe, cuda, "downloaded");
            if (!venvReusable && (!staged || !managedReusable) && !File.Exists(Path.Combine(env, "ready")))
                LauncherConfig.Write(Path.Combine(env, "ready"), "1");
            if (!staged)
            {
                LauncherConfig.Write(Path.Combine(root, Selector), Selection(python));
                if (venvReusable) WriteAdoptedState(root, python, installedVersion, cuda);
                EnsureModelsFolder(root);
            }
        }

        private static void ReportEnvironmentNotes()
        {
            string home = Environment.GetEnvironmentVariable("PYTHONHOME");
            string path = Environment.GetEnvironmentVariable("PYTHONPATH");
            if (!string.IsNullOrWhiteSpace(home) || !string.IsNullOrWhiteSpace(path))
            {
                DiagnosticsLog.Info(DiagnosticsArea.Environment, "安装 Basalt 环境", "环境隔离",
                    "检测到 PYTHONHOME/PYTHONPATH，已在子进程中隔离：" +
                    (string.IsNullOrWhiteSpace(home) ? "" : "PYTHONHOME=" + home + " ") +
                    (string.IsNullOrWhiteSpace(path) ? "" : "PYTHONPATH=" + path));
            }
            string offline = Environment.GetEnvironmentVariable("UV_OFFLINE");
            string downloads = Environment.GetEnvironmentVariable("UV_PYTHON_DOWNLOADS");
            if (!string.IsNullOrWhiteSpace(offline) || !string.IsNullOrWhiteSpace(downloads))
            {
                DiagnosticsLog.Info(DiagnosticsArea.Environment, "安装 Basalt 环境", "下载策略",
                    "UV_OFFLINE=" + (offline ?? "") + " UV_PYTHON_DOWNLOADS=" + (downloads ?? ""));
            }
        }

        // -----------------------------------------------------------------
        // VC++
        // -----------------------------------------------------------------
        private static bool VisualCppInstalled()
        {
            try
            {
                using (var registry = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,
                           RegistryView.Registry64))
                using (var key = registry.OpenSubKey(
                           @"SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64"))
                {
                    return key != null && Equals(key.GetValue("Installed"), 1) &&
                        Convert.ToInt32(key.GetValue("Minor", 0)) >= VcRedistMinimumMinor;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void EnsureVisualCpp(string root, Action<SetupProgressUpdate> progress,
            CancellationToken cancel)
        {
            string temp = Path.Combine(Path.GetTempPath(), "basalt-vc-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            string installer = Path.Combine(temp, "vc_redist.x64.exe");
            try
            {
                var monitor = new DownloadSpeedMonitor();
                Step(progress, 2, "正在下载 VC++ 运行库", 0.1, null, "VC++ 运行库");
                try
                {
                    FileDownloader.Download(
                        DownloadMirrors.VcRedist(),
                        installer, null, -1, cancel,
                        delegate(DownloadTick tick)
                        {
                            monitor.Report(tick.Received);
                            DownloadSlowState slow = monitor.Evaluate(true, true);
                            Bytes(progress, 2, "正在下载 VC++ 运行库", "VC++ 运行库",
                                tick.Received, tick.Total, monitor.BytesPerSecond,
                                slow == DownloadSlowState.Slow, tick.SourceName);
                        },
                        delegate(string path)
                        {
                            return IsPlausibleVcRedist(path) && VerifyMicrosoftInstaller(path);
                        });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new SetupException(InstallFailureKind.DownloadInterrupted,
                        SetupStage.VisualCpp, "下载 VC++ 运行库失败：" + ex.Message, ex,
                        ex.ToString(), FileDownloader.HostOf(DownloadMirrors.VcRedistPrimary), 0, 0);
                }

                Step(progress, 2, "正在验证安装包", 0.75, null, "vc_redist.x64.exe");
                long installerBytes = 0;
                try
                {
                    installerBytes = new FileInfo(installer).Length;
                }
                catch
                {
                }
                if (installerBytes < 1024L * 1024L || installerBytes > 200L * 1024L * 1024L)
                {
                    throw new SetupException(InstallFailureKind.HashMismatch,
                        SetupStage.VisualCpp,
                        "下载的 VC++ 安装包大小异常，可能不是有效安装包。", null,
                        "vc_redist size=" + installerBytes,
                        FileDownloader.HostOf(DownloadMirrors.VcRedistPrimary), 0, 0);
                }
                if (!VerifyMicrosoftInstaller(installer))
                {
                    throw new SetupException(InstallFailureKind.Certificate, SetupStage.VisualCpp,
                        "Microsoft 安装包签名验证失败。", null, null, null, 0, 0);
                }

                Waiting(progress, 2, "等待 Windows 安装授权", "等待 Windows 安装授权",
                    "vc_redist.x64.exe");
                int exitCode;
                using (var setup = Process.Start(new ProcessStartInfo(installer,
                           "/install /passive /norestart") { UseShellExecute = true }))
                {
                    if (setup == null)
                    {
                        throw new SetupException(InstallFailureKind.ProcessExit,
                            SetupStage.VisualCpp, "无法启动 VC++ 安装程序。", null, null, null, 0, 0);
                    }
                    if (!setup.WaitForExit(15 * 60 * 1000))
                    {
                        try { setup.Kill(); } catch { }
                        throw new SetupException(InstallFailureKind.StageTimeout,
                            SetupStage.VisualCpp, "Microsoft 运行库安装超时。", null, null, null, 0, 0);
                    }
                    exitCode = setup.ExitCode;
                }
                if (exitCode == 3010)
                {
                    throw new SetupException(InstallFailureKind.RestartRequired,
                        SetupStage.VisualCpp, "Microsoft 运行库已安装，需要重启 Windows。", null,
                        "vc_redist exit=3010", null, 0, 3010);
                }
                if (exitCode == 1638)
                {
                    // A newer runtime is already present; that is fine.
                    return;
                }
                if (exitCode != 0)
                {
                    throw new SetupException(InstallFailureKind.ProcessExit,
                        SetupStage.VisualCpp, "Microsoft 运行库安装失败：" + exitCode, null,
                        "vc_redist exit=" + exitCode, null, 0, exitCode);
                }
            }
            finally
            {
                DeleteDirectoryQuiet(temp);
            }
        }

        private static bool IsPlausibleVcRedist(string installer)
        {
            try
            {
                long bytes = new FileInfo(installer).Length;
                return bytes >= 1024L * 1024L && bytes <= 200L * 1024L * 1024L;
            }
            catch
            {
                return false;
            }
        }

        private static bool VerifyMicrosoftInstaller(string installer)
        {
            try
            {
                var check = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
                    @"WindowsPowerShell\v1.0\powershell.exe"),
                    "-NoProfile -NonInteractive -Command \"$s=Get-AuthenticodeSignature -LiteralPath $env:BASALT_VC_INSTALLER; " +
                    "if ($s.Status -ne 'Valid' -or $s.SignerCertificate.GetNameInfo('SimpleName',$false) -ne 'Microsoft Corporation'){exit 1}\"");
                check.UseShellExecute = false;
                check.CreateNoWindow = true;
                check.EnvironmentVariables["BASALT_VC_INSTALLER"] = installer;
                using (var verifier = Process.Start(check))
                {
                    if (verifier == null) return false;
                    if (!verifier.WaitForExit(60000))
                    {
                        try { verifier.Kill(); } catch { }
                        return false;
                    }
                    return verifier.ExitCode == 0;
                }
            }
            catch
            {
                return false;
            }
        }

        // -----------------------------------------------------------------
        // uv tool
        // -----------------------------------------------------------------
        internal static string ToolCacheDirectory
        {
            get
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrWhiteSpace(local))
                {
                    local = Path.GetTempPath();
                }
                return Path.Combine(local, "Basalt", "cache", "tools");
            }
        }

        private static string LocateUvExecutable(string folder)
        {
            string direct = Path.Combine(folder, "uv.exe");
            if (File.Exists(direct)) return direct;
            try
            {
                string[] found = Directory.GetFiles(folder, "uv.exe", SearchOption.AllDirectories);
                if (found.Length == 0) return null;
                foreach (string path in found)
                {
                    if (path.IndexOf(".data" + Path.DirectorySeparatorChar + "scripts",
                            StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return path;
                    }
                }
                return found[0];
            }
            catch
            {
                return null;
            }
        }

        private static string EnsureUvExecutable(string folder)
        {
            string direct = Path.Combine(folder, "uv.exe");
            if (File.Exists(direct)) return direct;
            string nested = LocateUvExecutable(folder);
            if (nested == null) return null;
            if (!string.Equals(Path.GetFullPath(nested), Path.GetFullPath(direct),
                    StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(nested, direct, true);
            }
            return direct;
        }

        // SHA-256 of scripts/uv.exe in the pinned, verified Windows wheel.
        internal static bool ValidUv(string exe)
        {
            return File.Exists(exe) && string.Equals(Hash(exe),
                "c2a8945544a94b91f5e9e2aee1515719db6460197f7a6f02ac3d238464e94159",
                StringComparison.OrdinalIgnoreCase);
        }

        private static string FindCachedUv(out bool reused)
        {
            reused = false;
            try
            {
                string folder = Path.Combine(ToolCacheDirectory, "uv-" + UvVersion);
                string exe = EnsureUvExecutable(folder);
                if (ValidUv(exe))
                {
                    reused = true;
                    return exe;
                }
                string wheel = Path.Combine(ToolCacheDirectory, UvFileName);
                if (File.Exists(wheel) && string.Equals(Hash(wheel), UvWheelHash,
                        StringComparison.OrdinalIgnoreCase))
                {
                    if (Directory.Exists(folder)) Directory.Delete(folder, true);
                    Directory.CreateDirectory(folder);
                    ZipFile.ExtractToDirectory(wheel, folder);
                    exe = EnsureUvExecutable(folder);
                    if (ValidUv(exe))
                    {
                        reused = true;
                        return exe;
                    }
                }
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Warn(DiagnosticsArea.Environment, "安装 Basalt 环境",
                    "第 3 / 8 步 · 安装工具", "无法复用安装工具缓存，将重新下载",
                    ex.ToString());
            }
            return null;
        }

        private static string InstallUv(Action<SetupProgressUpdate> progress, string operationId,
            CancellationToken cancel)
        {
            string folder = ToolCacheDirectory;
            Directory.CreateDirectory(folder);
            string wheel = Path.Combine(folder, UvFileName);
            var monitor = new DownloadSpeedMonitor();
            Step(progress, 3, "正在下载环境安装工具（uv）", 0.15, null, "uv " + UvVersion);

            DownloadOutcome outcome;
            try
            {
                outcome = FileDownloader.Download(
                    DownloadMirrors.UvWheel(UvWheelRelative, UvWheelUrl), wheel, UvWheelHash, -1,
                    cancel,
                    delegate(DownloadTick tick)
                    {
                        monitor.Report(tick.Received);
                        DownloadSlowState slow = monitor.Evaluate(true, true);
                        Bytes(progress, 3, "正在下载环境安装工具（uv）", "uv " + UvVersion,
                            tick.Received, tick.Total, monitor.BytesPerSecond,
                            slow == DownloadSlowState.Slow, tick.SourceName);
                    });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                InstallFailure failure = InstallFailureClassifier.Classify(ex, SetupStage.Tool);
                throw new SetupException(failure.Kind, SetupStage.Tool,
                    "下载环境安装工具失败：" + ex.Message, ex, ex.ToString(), failure.Domain,
                    failure.HttpStatus, 0);
            }
            if (!string.IsNullOrWhiteSpace(outcome.SwitchedReason))
            {
                DiagnosticsLog.Info(DiagnosticsArea.Environment, "安装 Basalt 环境",
                    "第 3 / 8 步 · 安装工具", outcome.SwitchedReason);
            }

            Step(progress, 3, "正在校验安装工具", 0.9, null, "uv " + UvVersion);
            string extract = Path.Combine(folder, "uv-" + UvVersion);
            try
            {
                if (Directory.Exists(extract)) Directory.Delete(extract, true);
                Directory.CreateDirectory(extract);
                ZipFile.ExtractToDirectory(wheel, extract);
                string exe = EnsureUvExecutable(extract);
                if (!ValidUv(exe))
                {
                    throw new InvalidDataException("安装工具包里没有 uv.exe。");
                }
                return exe;
            }
            catch (Exception ex)
            {
                throw new SetupException(InstallFailureKind.MissingFiles, SetupStage.Tool,
                    "安装工具解压失败：" + ex.Message, ex, ex.ToString(), null, 0, 0);
            }
        }

        // -----------------------------------------------------------------
        // Python environment
        // -----------------------------------------------------------------
        /// <summary>
        /// Finds an already installed CPython 3.12+ x64 before uv is allowed to
        /// download one. The search deliberately skips embedded/runtime
        /// interpreters shipped by other applications, including this
        /// launcher's own .basalt-runtime folder.
        /// </summary>
        internal static string FindSystemPython(out string version)
        {
            version = "";
            var candidates = new List<string>();

            string py = FindPyLauncher();
            if (!string.IsNullOrWhiteSpace(py))
            {
                AddFirstOutputLine(candidates, py);
            }
            AddPyLauncherList(candidates);

            foreach (string minor in new[] { "13", "14", "12" })
            {
                string key = @"SOFTWARE\Python\PythonCore\3." + minor + @"\InstallPath";
                AddRegistryPython(candidates, RegistryHive.LocalMachine, RegistryView.Registry64, key);
                AddRegistryPython(candidates, RegistryHive.CurrentUser, RegistryView.Registry64, key);
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                string relative = @"Python3" + minor + @"\python.exe";
                if (!string.IsNullOrWhiteSpace(local))
                    AddCandidate(candidates, Path.Combine(local, @"Programs\Python", relative));
                if (!string.IsNullOrWhiteSpace(programFiles))
                    AddCandidate(candidates, Path.Combine(programFiles, relative));
                AddCandidate(candidates, Path.Combine(@"C:\", relative));
            }

            string where = Path.Combine(Environment.SystemDirectory, "where.exe");
            if (File.Exists(where))
            {
                CommandResult found = RunCommand(where, "python.exe", Environment.CurrentDirectory,
                    null, 10000, null);
                if (!found.TimedOut && found.ExitCode == 0)
                {
                    AddOutputLines(candidates, found.Output.ToString());
                }
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < candidates.Count; i++)
            {
                string candidate = candidates[i];
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                string full;
                try { full = Path.GetFullPath(candidate.Trim().Trim('"')); }
                catch { continue; }
                if (!File.Exists(full) || IsUnsafeSystemPython(full)) continue;
                if (!seen.Add(full)) continue;

                string currentVersion;
                bool compatible;
                string detail;
                if (ProbeInterpreter(full, Environment.CurrentDirectory,
                        out currentVersion, out compatible, out detail) && compatible)
                {
                    version = currentVersion;
                    return full;
                }
            }
            return null;
        }

        private static void AddFirstOutputLine(List<string> candidates, string exe)
        {
            CommandResult result = RunCommand(exe,
                "-3.13 -c \"import sys;print(sys.executable)\"",
                Environment.CurrentDirectory, null, 15000, null);
            if (result.TimedOut || result.ExitCode != 0) return;
            AddOutputLines(candidates, result.Output.ToString());
        }

        private static void AddPyLauncherList(List<string> candidates)
        {
            string py = FindPyLauncher();
            if (string.IsNullOrWhiteSpace(py)) return;
            CommandResult result = RunCommand(py, "-0p", Environment.CurrentDirectory,
                null, 10000, null);
            if (result.TimedOut || result.ExitCode != 0) return;

            string[] lines = result.Output.ToString().Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                int version = line.IndexOf("-V:", StringComparison.OrdinalIgnoreCase);
                if (version < 0) continue;
                int separator = line.IndexOf(' ', version);
                if (separator < 0) continue;
                string path = line.Substring(separator).Trim();
                if (path.StartsWith("*")) path = path.Substring(1).Trim();
                if (path.Length > 0) AddCandidate(candidates, path);
            }
        }

        private static string FindPyLauncher()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(local))
            {
                AddCandidate(candidates, Path.Combine(local,
                    @"Programs\Python\Launcher\py.exe"));
            }
            AddCandidate(candidates, Path.Combine(Environment.SystemDirectory, "py.exe"));
            string windows = Path.GetDirectoryName(Environment.SystemDirectory);
            if (!string.IsNullOrWhiteSpace(windows))
            {
                AddCandidate(candidates, Path.Combine(windows, "py.exe"));
            }

            string where = Path.Combine(Environment.SystemDirectory, "where.exe");
            if (File.Exists(where))
            {
                CommandResult result = RunCommand(where, "py.exe", Environment.CurrentDirectory,
                    null, 10000, null);
                if (!result.TimedOut && result.ExitCode == 0)
                {
                    AddOutputLines(candidates, result.Output.ToString());
                }
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                try
                {
                    string path = Path.GetFullPath(candidates[i].Trim().Trim('"'));
                    if (File.Exists(path)) return path;
                }
                catch
                {
                }
            }
            return null;
        }

        private static void AddOutputLines(List<string> candidates, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length > 0) AddCandidate(candidates, line.Trim('"'));
            }
        }

        private static void AddCandidate(List<string> candidates, string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            candidates.Add(path);
        }

        private static void AddRegistryPython(List<string> candidates, RegistryHive hive,
            RegistryView view, string subkey)
        {
            try
            {
                using (RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, view))
                using (RegistryKey key = baseKey.OpenSubKey(subkey))
                {
                    if (key == null) return;
                    object executable = key.GetValue("ExecutablePath");
                    if (executable != null) AddCandidate(candidates, executable.ToString());
                    object install = key.GetValue(null);
                    if (install != null)
                    {
                        AddCandidate(candidates, Path.Combine(install.ToString(), "python.exe"));
                    }
                }
            }
            catch
            {
            }
        }

        private static bool IsUnsafeSystemPython(string path)
        {
            string lower = path.ToLowerInvariant();
            return lower.IndexOf(@"\doubao\") >= 0 ||
                lower.IndexOf("sandbox_runtime") >= 0 ||
                lower.IndexOf(@"\windowsapps\") >= 0 ||
                lower.IndexOf(@".basalt-runtime\") >= 0;
        }

        private static string CreatePythonEnvironment(string uvExe, string env, string home,
            string root, Action<SetupProgressUpdate> progress, CancellationToken cancel, bool forceManaged)
        {
            bool offline = IsTruthy(Environment.GetEnvironmentVariable("UV_OFFLINE"));
            string downloads = Environment.GetEnvironmentVariable("UV_PYTHON_DOWNLOADS");

            string systemVersion = "";
            string systemPython = forceManaged ? null : FindSystemPython(out systemVersion);
            if (string.IsNullOrWhiteSpace(systemPython))
            {
                if (offline)
                {
                    throw new SetupException(InstallFailureKind.OfflinePolicy, SetupStage.Python,
                        "UV_OFFLINE 已启用，且本机没有可用的 Python 3.12 或更高版本 x64。", null,
                        "UV_OFFLINE=" + Environment.GetEnvironmentVariable("UV_OFFLINE") +
                        " UV_PYTHON_DOWNLOADS=" + (downloads ?? ""), null, 0, 0);
                }
                if (string.Equals(downloads, "never", StringComparison.OrdinalIgnoreCase))
                {
                    throw new SetupException(InstallFailureKind.OfflinePolicy, SetupStage.Python,
                        "UV_PYTHON_DOWNLOADS=never，且本机没有可用的 Python 3.12 或更高版本 x64。", null,
                        "UV_PYTHON_DOWNLOADS=never", null, 0, 0);
                }
            }

            string pythonDir = Path.Combine(home, "python");
            string cacheDir = Path.Combine(home, "cache");
            Directory.CreateDirectory(pythonDir);
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(Path.GetDirectoryName(env));

            var envVars = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "UV_PYTHON_INSTALL_DIR", pythonDir },
                { "UV_CACHE_DIR", cacheDir },
                { "UV_NO_CONFIG", "1" }
            };
            if (!string.IsNullOrWhiteSpace(downloads))
            {
                envVars["UV_PYTHON_DOWNLOADS"] = downloads;
            }

            string configuredMirror = Environment.GetEnvironmentVariable(
                "UV_PYTHON_INSTALL_MIRROR");
            string managedSource = string.IsNullOrWhiteSpace(configuredMirror)
                ? "npmmirror 国内镜像"
                : "自定义 Python 镜像";
            envVars["UV_PYTHON_INSTALL_MIRROR"] = string.IsNullOrWhiteSpace(configuredMirror)
                ? DownloadMirrors.PythonStandaloneMirror
                : configuredMirror;

            bool sawExtract = false;
            bool sawInterpreter = false;
            bool sawDownloaded = false;
            long downloadBytes = 0;
            var downloadClock = Stopwatch.StartNew();
            string activeSource = managedSource;
            CommandResult result = null;
            bool usedSystem = false;

            Action<string> onLine = delegate(string line)
            {
                string text = line ?? "";
                if (text.IndexOf("Downloading", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    long size = ParseDownloadSize(text);
                    if (size > 0) downloadBytes = size;
                    Step(progress, 4, "正在从 " + activeSource + " 下载 Python 3.13", 0.35,
                        null, "Python 3.13", activeSource);
                }
                else if (text.IndexOf("Downloaded", StringComparison.OrdinalIgnoreCase) >= 0 &&
                         !sawDownloaded)
                {
                    sawDownloaded = true;
                    double seconds = Math.Max(0.1, downloadClock.Elapsed.TotalSeconds);
                    double speed = downloadBytes > 0 ? downloadBytes / seconds : 0;
                    if (downloadBytes > 0)
                    {
                        Bytes(progress, 4, "Python 3.13 下载完成", "Python 3.13",
                            downloadBytes, downloadBytes, speed, false, activeSource);
                    }
                    else
                    {
                        Step(progress, 4, "Python 3.13 下载完成", 0.55,
                            "用时 " + seconds.ToString("0.0", CultureInfo.InvariantCulture) +
                            " 秒", "Python 3.13", activeSource);
                    }
                }
                else if (text.IndexOf("Extract", StringComparison.OrdinalIgnoreCase) >= 0 &&
                         !sawExtract)
                {
                    sawExtract = true;
                    Step(progress, 4, "正在解压 Python", 0.6, null, "Python 3.13");
                }
                else if (text.IndexOf("Using CPython", StringComparison.OrdinalIgnoreCase) >= 0 &&
                         !sawInterpreter)
                {
                    sawInterpreter = true;
                    Step(progress, 4, "正在创建 Basalt 的 Python 环境", 0.8, null,
                        ExtractUsing(text));
                }
            };

            if (!string.IsNullOrWhiteSpace(systemPython))
            {
                usedSystem = true;
                activeSource = "本机 Python " + systemVersion;
                Step(progress, 4, "已找到系统 Python " + systemVersion + "，正在创建环境",
                    0.2, null, activeSource, activeSource);
                result = RunCommand(uvExe,
                    "venv --no-config --python " + Quote(systemPython) + " " + Quote(env),
                    root, envVars, 5 * 60 * 1000, onLine, cancel);
                if (result.ExitCode != 0)
                {
                    DiagnosticsLog.Warn(DiagnosticsArea.Environment, "安装 Basalt 环境",
                        "第 4 / 8 步 · Python",
                        "系统 Python 创建环境失败，改用 Basalt 管理的 Python",
                        Tail(result.AllText, 500));
                    DeleteDirectoryQuiet(env);
                    usedSystem = false;
                }
            }

            if (!usedSystem)
            {
                activeSource = managedSource;
                downloadClock.Restart();
                sawExtract = false;
                sawInterpreter = false;
                sawDownloaded = false;
                downloadBytes = 0;
                Step(progress, 4, "正在从 " + activeSource + " 下载 Python 3.13", 0.2,
                    null, "Python 3.13", activeSource);
                result = RunCommand(uvExe,
                    "venv --no-config --managed-python --python 3.13 " + Quote(env),
                    root, envVars, 10 * 60 * 1000, onLine, cancel);

                if ((result.ExitCode != 0 || result.TimedOut) &&
                    (result.TimedOut || LooksLikeNetwork(result.AllText)))
                {
                    DiagnosticsLog.Warn(DiagnosticsArea.Environment, "安装 Basalt 环境",
                        "第 4 / 8 步 · Python",
                        result.TimedOut
                            ? "国内 Python 镜像超时，正在切换官方源重试"
                            : "国内 Python 镜像未完成，正在切换官方源重试",
                        Tail(result.AllText, 500));
                    DeleteDirectoryQuiet(env);
                    envVars.Remove("UV_PYTHON_INSTALL_MIRROR");
                    activeSource = "官方 astral.sh";
                    downloadClock.Restart();
                    sawExtract = false;
                    sawInterpreter = false;
                    sawDownloaded = false;
                    downloadBytes = 0;
                    Step(progress, 4, "国内镜像未完成，正在切换官方源", 0.2,
                        null, "Python 3.13", activeSource);
                    result = RunCommand(uvExe,
                        "venv --no-config --managed-python --python 3.13 " + Quote(env),
                        root, envVars, 20 * 60 * 1000, onLine, cancel);
                }
            }

            string output = result == null ? "" : result.AllText;
            if (result == null)
            {
                throw new SetupException(InstallFailureKind.ProcessExit, SetupStage.Python,
                    "没有执行 Python 环境安装。", null, output, null, 0, 0);
            }
            if (result.TimedOut)
            {
                throw new SetupException(InstallFailureKind.StageTimeout, SetupStage.Python,
                    "创建 Python 环境超时。", null, output, null, 0, 0);
            }
            if (result.ExitCode != 0)
            {
                bool offlineError = output.IndexOf("UV_OFFLINE", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    output.IndexOf("offline", StringComparison.OrdinalIgnoreCase) >= 0;
                InstallFailureKind kind = offlineError
                    ? InstallFailureKind.OfflinePolicy
                    : (LooksLikeNetwork(output)
                        ? InstallFailureKind.DownloadTimeout
                        : InstallFailureKind.ProcessExit);
                throw new SetupException(kind, SetupStage.Python,
                    "创建 Python 环境失败：" + Tail(output, 1200), null, output,
                    activeSource, 0, result.ExitCode);
            }

            string python = ManagedPython(env);
            if (!File.Exists(python) || !File.Exists(Path.Combine(env, "pyvenv.cfg")))
            {
                throw new SetupException(InstallFailureKind.CorruptEnvironment, SetupStage.Python,
                    "创建 Python 环境后缺少解释器或 pyvenv.cfg。", null, output, null, 0, 0);
            }
            Step(progress, 4, "已创建 Basalt 的 Python 环境", 1,
                usedSystem
                    ? "已复用系统 Python " + systemVersion
                    : (sawDownloaded ? "已下载 Python 3.13（" + activeSource + "）" : null),
                usedSystem ? "Python " + systemVersion : "Python 3.13");
            DiagnosticsLog.Info(DiagnosticsArea.Environment, "安装 Basalt 环境",
                "第 4 / 8 步 · Python", "来源 " + activeSource + Environment.NewLine +
                Tail(output, 400));
            return python;
        }

        private static long ParseDownloadSize(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return 0;
            int open = line.IndexOf('(');
            if (open < 0) return 0;
            int close = line.IndexOf("MiB", open + 1, StringComparison.OrdinalIgnoreCase);
            if (close <= open + 1) return 0;
            string value = line.Substring(open + 1, close - open - 1).Trim();
            double mib;
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out mib)) return 0;
            return (long)(mib * 1024 * 1024);
        }

        private static string ExtractUsing(string line)
        {
            int index = line.IndexOf("Using CPython", StringComparison.OrdinalIgnoreCase);
            if (index < 0) return "Python 3.13";
            string text = line.Substring(index);
            int at = text.IndexOf(" interpreter", StringComparison.OrdinalIgnoreCase);
            if (at > 0) text = text.Substring(0, at);
            return text.Trim();
        }

        // -----------------------------------------------------------------
        // Dependencies and CUDA packages
        // -----------------------------------------------------------------
        private static void InstallRequirements(string uvExe, string python, string root,
            string requirements, Action<SetupProgressUpdate> progress, string operationId, CancellationToken cancel)
        {
            Step(progress, 5, "正在读取 Python 依赖列表", 0.1, null,
                Path.GetFileName(requirements));
            int count = CountRequirements(requirements);
            Step(progress, 5, "正在准备 Python 依赖", 0.25, null,
                count > 0 ? count + " 个依赖" : Path.GetFileName(requirements));
            InstallPackages(uvExe, python, root, "-r " + Quote(requirements), progress, 5,
                "Python 依赖", operationId, 0.35, 0.95, cancel);
            Step(progress, 5, "Python 依赖已安装", 1, "Python 依赖已安装",
                count > 0 ? count + " 个依赖" : null);
        }

        private static int CountRequirements(string requirements)
        {
            try
            {
                int count = 0;
                foreach (string raw in File.ReadAllLines(requirements))
                {
                    string line = (raw ?? "").Trim();
                    if (line.Length == 0 || line[0] == '#') continue;
                    count++;
                }
                return count;
            }
            catch
            {
                return 0;
            }
        }

        private static void InstallCuda(string uvExe, string python, string root,
            Action<SetupProgressUpdate> progress, string operationId, CancellationToken cancel)
        {
            Step(progress, 6, "正在检查 CUDA 运行库", 0.1, null, "cudart / cuBLAS");
            Step(progress, 6, "正在下载 CUDA 运行库或显卡加速组件（cuBLAS）", 0.35, null,
                "nvidia-cuda-runtime " + CudaRuntimeVersion + " · nvidia-cublas " + CublasVersion);
            InstallPackages(uvExe, python, root,
                "--reinstall-package nvidia-cuda-runtime --reinstall-package nvidia-cublas " +
                "nvidia-cuda-runtime==" + CudaRuntimeVersion + " nvidia-cublas==" + CublasVersion,
                progress, 6, "CUDA 运行库", operationId, 0.4, 0.85, cancel,
                DownloadMirrors.CudaPypiIndexes());
            Step(progress, 6, "CUDA 组件已安装", 0.9, null, "cudart / cuBLAS");
        }

        private static void InstallPackages(string uvExe, string python, string root,
            string packageArgs, Action<SetupProgressUpdate> progress, int step, string component,
            string operationId, double start, double end, CancellationToken cancel,
            IList<DownloadEndpoint> indexOverride = null)
        {
            var indexes = indexOverride ?? DownloadMirrors.PypiIndexes();
            string forcedIndex = Environment.GetEnvironmentVariable("UV_DEFAULT_INDEX");
            if (string.IsNullOrWhiteSpace(forcedIndex))
            {
                forcedIndex = Environment.GetEnvironmentVariable("UV_INDEX");
            }
            bool noIndex = IsTruthy(Environment.GetEnvironmentVariable("UV_NO_INDEX"));
            var attempts = new List<string>();
            CommandResult last = null;
            string lastIndexName = "";
            string lastIndexUrl = "";

            int count = noIndex || !string.IsNullOrWhiteSpace(forcedIndex) ? 1 : indexes.Count;
            for (int i = 0; i < count; i++)
            {
                string indexUrl = "";
                string indexName;
                if (noIndex)
                {
                    indexName = "仅缓存（UV_NO_INDEX）";
                }
                else if (!string.IsNullOrWhiteSpace(forcedIndex))
                {
                    indexUrl = forcedIndex;
                    indexName = "环境变量指定的索引";
                }
                else
                {
                    indexUrl = indexes[i].Url;
                    indexName = indexes[i].Name;
                }

                string args = "pip install --no-config --python " + Quote(python);
                if (!string.IsNullOrWhiteSpace(indexUrl))
                {
                    args += " --index-url " + Quote(indexUrl);
                }
                args += " " + packageArgs;

                if (i > 0)
                {
                    Step(progress, step, "正在切换到" + indexName, null, null, component);
                    DiagnosticsLog.Info(DiagnosticsArea.Environment, "安装 Basalt 环境",
                        "第 " + step + " / 8 步 · 下载来源",
                        "切换到" + indexName + "：" + indexUrl);
                }

                string currentPackage = component;
                double sub = start;
                lastIndexName = indexName;
                lastIndexUrl = indexUrl;
                CommandResult result = RunCommand(uvExe, args, root, null, 60 * 60 * 1000,
                    delegate(string line)
                    {
                        string text = (line ?? "").Trim();
                        if (text.Length == 0) return;
                        string package = ParsePackageName(text);
                        if (!string.IsNullOrWhiteSpace(package)) currentPackage = package;
                        if (text.IndexOf("Prepared", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            sub = Math.Max(sub, start + (end - start) * 0.75);
                        }
                        else if (text.IndexOf("Installed", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 text.IndexOf("Audited", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            sub = end;
                        }
                        else if (text.IndexOf("Resolved", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            sub = Math.Max(sub, start + (end - start) * 0.35);
                        }
                        else if (text.IndexOf("Downloading", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                 text.IndexOf("Preparing", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            sub = Math.Max(sub, start + (end - start) * 0.55);
                        }
                        Step(progress, step, "正在安装 " + component, sub, null, currentPackage,
                            indexName);
                    }, cancel);
                last = result;
                if (result.TimedOut)
                {
                    attempts.Add(indexName + ": 超时");
                    DiagnosticsLog.Warn(DiagnosticsArea.Environment, "安装 Basalt 环境",
                        "第 " + step + " / 8 步 · 下载来源",
                        indexName + " 超时，尝试下一个来源", Tail(result.AllText, 600));
                    if (i + 1 < count)
                    {
                        Step(progress, step, "当前来源超时，正在切换到下一个来源", null, null,
                            component);
                        continue;
                    }
                    throw new SetupException(InstallFailureKind.StageTimeout, StepStage(step),
                        "安装 " + component + " 超时。", null, result.AllText,
                        FileDownloader.HostOf(indexUrl), 0, 0);
                }
                if (result.ExitCode == 0)
                {
                    if (i > 0)
                    {
                        DiagnosticsLog.Info(DiagnosticsArea.Environment, "安装 Basalt 环境",
                            "第 " + step + " / 8 步 · 下载来源", "使用" + indexName + "完成");
                    }
                    Step(progress, step, "正在安装 " + component, end, null, currentPackage,
                        indexName);
                    return;
                }

                attempts.Add(indexName + ": " + Tail(result.AllText, 300));
                if (!LooksLikeNetwork(result.AllText))
                {
                    throw new SetupException(InstallFailureKind.ProcessExit, StepStage(step),
                        "安装 " + component + " 失败：" + Tail(result.AllText, 1200), null,
                        result.AllText, FileDownloader.HostOf(indexUrl), 0, result.ExitCode);
                }
                DiagnosticsLog.Warn(DiagnosticsArea.Environment, "安装 Basalt 环境",
                    "第 " + step + " / 8 步 · 下载来源",
                    indexName + " 未完成，尝试下一个来源", Tail(result.AllText, 600));
            }

            string detail = last == null ? "" : last.AllText;
            int status = HttpStatusFromText(detail);
            InstallFailureKind kind = status == 403
                ? InstallFailureKind.HttpForbidden
                : (status == 429 ? InstallFailureKind.HttpRateLimited : InstallFailureKind.DownloadTimeout);
            throw new SetupException(kind, StepStage(step),
                "所有下载来源都未完成：" + string.Join("；", attempts.ToArray()), null,
                detail + Environment.NewLine + "尝试过的来源：" + string.Join("；", attempts.ToArray()),
                FileDownloader.HostOf(lastIndexUrl), status, 0);
        }

        private static string ParsePackageName(string line)
        {
            string[] markers = { "Downloading ", "Preparing ", "Installing ", "Downloaded " };
            for (int i = 0; i < markers.Length; i++)
            {
                int index = line.IndexOf(markers[i], StringComparison.OrdinalIgnoreCase);
                if (index < 0) continue;
                string text = line.Substring(index + markers[i].Length).Trim();
                int space = text.IndexOf(' ');
                if (space > 0) text = text.Substring(0, space);
                text = text.Trim('(', ')', '…', '.');
                if (text.Length > 0 && text.Length < 80) return text;
            }
            return null;
        }

        private static SetupStage StepStage(int step)
        {
            if (step >= 6) return SetupStage.Cuda;
            if (step == 5) return SetupStage.Dependencies;
            if (step == 4) return SetupStage.Python;
            if (step == 3) return SetupStage.Tool;
            if (step == 2) return SetupStage.VisualCpp;
            return SetupStage.Check;
        }

        private static bool LooksLikeNetwork(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string[] markers =
            {
                "error sending request", "failed to download", "timed out", "timeout",
                "connection", "dns error", "certificate", "tcp connect", "network",
                "unable to connect", "connection reset", "403", "forbidden", "502", "503", "504", "429"
            };
            for (int i = 0; i < markers.Length; i++)
            {
                if (text.IndexOf(markers[i], StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        // -----------------------------------------------------------------
        // Probes
        // -----------------------------------------------------------------
        private static bool ProbeInterpreter(string python, string workingDirectory,
            out string version, out bool compatible, out string detail)
        {
            version = "";
            compatible = false;
            detail = "";
            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "PYTHONNOUSERSITE", "1" },
                { "PYTHONIOENCODING", "utf-8" }
            };
            CommandResult result = RunCommand(python,
                "-B -c \"import sys,struct;print('%d.%d.%d|%d' % (sys.version_info[0],sys.version_info[1],sys.version_info[2],struct.calcsize('P')*8))\"",
                workingDirectory, variables, 90000, null);
            if (result.TimedOut)
            {
                detail = "解释器启动超时。";
                return false;
            }
            if (result.ExitCode != 0)
            {
                detail = "解释器无法运行：" + Tail(result.AllText, 400);
                return false;
            }
            string line = FirstLine(result.Output.ToString());
            string[] parts = line.Split('|');
            if (parts.Length != 2)
            {
                detail = "解释器返回了无法识别的版本信息。";
                return false;
            }
            version = parts[0].Trim();
            int bits;
            int.TryParse(parts[1].Trim(), out bits);
            string[] numbers = version.Split('.');
            int major = 0, minor = 0;
            if (numbers.Length >= 2)
            {
                int.TryParse(numbers[0], out major);
                int.TryParse(numbers[1], out minor);
            }
            compatible = CompatiblePython(major, minor, bits);
            if (!compatible)
            {
                detail = "版本 " + version + "（" + bits + " 位）";
            }
            return true;
        }

        internal static bool CompatiblePython(int major, int minor, int bits)
        {
            return major == 3 && minor >= 12 && bits == 64;
        }

        private static bool CanReuse(string python, string package, string root)
        {
            if (!File.Exists(python) ||
                !File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(python)), "pyvenv.cfg")))
                return false;
            try
            {
                string version, detail;
                bool compatible;
                return ProbeInterpreter(python, root, out version, out compatible, out detail) &&
                    compatible && ProbeModules(python, package, root, out detail) && CheckCuda(python, root).Ready;
            }
            catch (System.ComponentModel.Win32Exception) { return false; }
            catch (IOException) { return false; }
        }

        private static bool ProbeModules(string python, string workingDirectory,
            string manifestDirectory, out string detail)
        {
            detail = "";
            // The pin list lives in the working directory as a requirements.txt
            // only for v0.7.x packages. v0.10.0 ships pyproject.toml + uv.lock,
            // so the pins are passed in-memory when no requirements.txt is
            // present; the import check itself is identical either way.
            string pinFile = Path.Combine(workingDirectory ?? "", "requirements.txt");
            bool hasPinFile = File.Exists(pinFile);
            string pinsInline = "";
            if (!hasPinFile)
            {
                List<string> lines = DependencyLines(
                    string.IsNullOrWhiteSpace(manifestDirectory) ? workingDirectory : manifestDirectory);
                if (lines == null) lines = new List<string>();
                var builder = new StringBuilder();
                foreach (string line in lines)
                {
                    if (builder.Length > 0) builder.Append(";");
                    builder.Append(line);
                }
                pinsInline = builder.ToString();
            }
            var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "PYTHONNOUSERSITE", "1" },
                { "PYTHONIOENCODING", "utf-8" }
            };
            string pinSource = hasPinFile
                ? "lines=pathlib.Path('requirements.txt').read_text(encoding='utf-8-sig').splitlines();"
                : "lines=(" + PythonQuote(pinsInline) + ").split(';');";
            CommandResult result = RunCommand(python,
                "-B -c \"import importlib.metadata as md, pathlib, sys; " +
                pinSource +
                "pins=[s.split('#')[0].strip().split('==',1) for s in lines if '==' in s.split('#')[0]]; " +
                "bad=[n+'=='+v+' (found '+md.version(n.strip())+')' for n,v in pins if md.version(n.strip())!=v.strip()]; " +
                "bad and sys.exit('Version mismatch: '+', '.join(bad)); " +
                "import jinja2, numpy, PIL, pypdf, psutil, regex, yaml, serve.server\"",
                workingDirectory, variables, 5 * 60 * 1000, null);
            if (result.TimedOut)
            {
                detail = "服务依赖导入超时。";
                return false;
            }
            detail = result.AllText;
            return result.ExitCode == 0;
        }

        // Wraps a value in single quotes for the -c script, escaping the two
        // characters that would otherwise break the shell-level quoting.
        private static string PythonQuote(string value)
        {
            return "'" + (value ?? "")
                .Replace("\\", "\\\\").Replace("'", "\\'") + "'";
        }

        private static List<string> LibraryDirectories(string python)
        {
            var dirs = new List<string>();
            if (!string.IsNullOrWhiteSpace(python))
            {
                try
                {
                    string env = Path.GetDirectoryName(Path.GetDirectoryName(python));
                    string libs = Path.Combine(env, "Lib", "site-packages", "nvidia");
                    if (Directory.Exists(libs))
                    {
                        dirs.AddRange(Directory.GetFiles(libs, "*.dll", SearchOption.AllDirectories)
                            .Select(Path.GetDirectoryName)
                            .Where(delegate(string value) { return !string.IsNullOrWhiteSpace(value); })
                            .Distinct(StringComparer.OrdinalIgnoreCase));
                    }
                }
                catch
                {
                }
            }
            string cudaPath = Environment.GetEnvironmentVariable("CUDA_PATH");
            if (!string.IsNullOrWhiteSpace(cudaPath))
            {
                string bin = Path.Combine(cudaPath, "bin");
                string x64 = Path.Combine(bin, "x86_64");
                if (Directory.Exists(x64)) dirs.Add(x64);
                if (Directory.Exists(bin)) dirs.Add(bin);
            }
            return dirs;
        }

        internal static CudaLoadResult CheckCuda(string python, string root)
        {
            var result = new CudaLoadResult();
            var dirs = LibraryDirectories(python);
            var files = new List<string>();
            var missing = new List<string>();
            string env = Path.GetDirectoryName(Path.GetDirectoryName(python)) + Path.DirectorySeparatorChar;
            foreach (string name in new[] { "cudart64_13.dll", "cublasLt64_13.dll", "cublas64_13.dll" })
            {
                string file = dirs.Select(dir => Path.Combine(dir, name)).FirstOrDefault(File.Exists);
                if (file == null) missing.Add(name);
                else
                {
                    files.Add(file);
                    if (!file.StartsWith(env, StringComparison.OrdinalIgnoreCase)) result.ReusedToolkit = true;
                }
            }
            if (missing.Count > 0)
            {
                result.Detail = "缺少 CUDA 13 运行库：" + string.Join("、", missing);
                return result;
            }

            string script = Path.Combine(Path.GetTempPath(),
                "basalt-cuda-check-" + Guid.NewGuid().ToString("N") + ".py");
            try
            {
                var text = new StringBuilder();
                text.AppendLine("import os, sys, ctypes");
                text.AppendLine("dirs = [");
                foreach (string dir in dirs)
                {
                    text.AppendLine("    r" + Quote(dir) + ",");
                }
                text.AppendLine("]");
                text.AppendLine("handles = []");
                text.AppendLine("for d in dirs:");
                text.AppendLine("    if os.path.isdir(d):");
                text.AppendLine("        try: handles.append(os.add_dll_directory(d))");
                text.AppendLine("        except Exception: pass");
                text.AppendLine("        os.environ['PATH'] = d + os.pathsep + os.environ.get('PATH','')");
                text.AppendLine("files = [");
                foreach (string file in files)
                {
                    text.AppendLine("    r" + Quote(file) + ",");
                }
                text.AppendLine("]");
                text.AppendLine("loaded = []");
                text.AppendLine("for f in files:");
                text.AppendLine("    handles.append(ctypes.WinDLL(f))");
                text.AppendLine("    loaded.append(os.path.basename(f))");
                text.AppendLine("print('CUDA_OK ' + ' '.join(loaded))");
                File.WriteAllText(script, text.ToString(), new UTF8Encoding(false));

                var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    { "PYTHONNOUSERSITE", "1" },
                    { "PYTHONIOENCODING", "utf-8" }
                };
                CommandResult run = RunCommand(python, "-B " + Quote(script), root, variables,
                    120000, null);
                result.Files.AddRange(files);
                if (run.ExitCode == 0 &&
                    run.Output.ToString().IndexOf("CUDA_OK", StringComparison.Ordinal) >= 0)
                {
                    result.Ready = true;
                    foreach (string file in files) result.Detail += Path.GetFileName(file) + " ";
                    result.Detail = "已加载 " + result.Detail.Trim();
                    return result;
                }
                result.Detail = Tail(run.AllText, 900);
                return result;
            }
            catch (Exception ex)
            {
                result.Detail = ex.Message;
                return result;
            }
            finally
            {
                try { if (File.Exists(script)) File.Delete(script); } catch { }
            }
        }

        // -----------------------------------------------------------------
        // State
        // -----------------------------------------------------------------
        private static void WriteState(string env, string requirements, string pythonVersion,
            string uvExe, CudaLoadResult cuda, string mode)
        {
            try
            {
                var lines = new List<string>();
                lines.Add("schema=1");
                lines.Add("python=" + pythonVersion);
                lines.Add("uv=" + UvVersion);
                // Identity of the manifest the environment was built from.
                // HashText works on content, so a synthesised requirements.txt
                // and the original pyproject.toml/uv.lock both hash cleanly.
                lines.Add("requirements_sha256=" + HashText(
                    File.Exists(requirements) ? File.ReadAllText(requirements) : ""));
                lines.Add("cuda_runtime=" + CudaRuntimeVersion);
                lines.Add("cublas=" + CublasVersion);
                lines.Add("mode=" + mode);
                lines.Add("verified=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                lines.Add("cuda_files=" + string.Join(";", cuda.Files.ToArray()));
                lines.Add("cuda_toolkit=" + (cuda.ReusedToolkit ? "local" : "wheel"));
                lines.Add("uv_exe=" + (uvExe ?? ""));
                Directory.CreateDirectory(env);
                File.WriteAllLines(Path.Combine(env, "state.ini"), lines.ToArray(),
                    new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Warn(DiagnosticsArea.Environment, "安装 Basalt 环境",
                    "第 8 / 8 步 · 保存", "环境状态文件写入失败，但环境仍可使用", ex.Message);
            }
        }

        private static void WriteAdoptedState(string root, string python, string version,
            CudaLoadResult cuda)
        {
            try
            {
                string folder = RuntimeRoot(root);
                Directory.CreateDirectory(folder);
                var lines = new List<string>
                {
                    "schema=1",
                    "adopted=" + python,
                    "python=" + version,
                    "verified=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    "cuda_toolkit=" + (cuda.ReusedToolkit ? "local" : "wheel")
                };
                File.WriteAllLines(Path.Combine(folder, "adopted.ini"), lines.ToArray(),
                    new UTF8Encoding(false));
            }
            catch
            {
            }
        }

        // -----------------------------------------------------------------
        // Process helpers
        // -----------------------------------------------------------------
        internal sealed class CommandResult
        {
            internal int ExitCode;
            internal bool TimedOut;
            internal readonly StringBuilder Output = new StringBuilder();
            internal readonly StringBuilder Errors = new StringBuilder();

            internal string AllText
            {
                get { return (Output.ToString() + Environment.NewLine + Errors).Trim(); }
            }
        }

        internal static CommandResult RunCommand(string exe, string args, string cwd,
            IDictionary<string, string> variables, int timeoutMilliseconds, Action<string> onLine,
            CancellationToken cancel = default(CancellationToken))
        {
            cancel.ThrowIfCancellationRequested();
            var result = new CommandResult();
            var psi = new ProcessStartInfo(exe, args)
            {
                WorkingDirectory = cwd,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            // Never inherit another interpreter's search path.
            try
            {
                psi.EnvironmentVariables.Remove("PYTHONHOME");
                psi.EnvironmentVariables.Remove("PYTHONPATH");
            }
            catch
            {
            }
            if (variables != null)
            {
                foreach (KeyValuePair<string, string> pair in variables)
                {
                    psi.EnvironmentVariables[pair.Key] = pair.Value;
                }
            }

            var gate = new object();
            using (var process = new Process())
            {
                process.StartInfo = psi;
                process.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (gate) result.Output.AppendLine(e.Data);
                    if (onLine != null)
                    {
                        try { onLine(e.Data); } catch { }
                    }
                };
                process.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    lock (gate) result.Errors.AppendLine(e.Data);
                    if (onLine != null)
                    {
                        try { onLine(e.Data); } catch { }
                    }
                };
                EngineCapabilities.StartProbe(process);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                var clock = Stopwatch.StartNew();
                bool exited = process.WaitForExit(0);
                while (!exited && !cancel.IsCancellationRequested &&
                    clock.ElapsedMilliseconds < timeoutMilliseconds)
                {
                    int remaining = Math.Max(1, timeoutMilliseconds - (int)clock.ElapsedMilliseconds);
                    exited = process.WaitForExit(Math.Min(remaining, 100));
                }
                if (!exited)
                {
                    result.TimedOut = true;
                    try
                    {
                        using (var killer = Process.Start(new ProcessStartInfo(
                            Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                            "/F /T /PID " + process.Id)
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true
                        }))
                        {
                            if (killer != null) killer.WaitForExit(5000);
                        }
                    }
                    catch
                    {
                    }
                    if (!process.WaitForExit(1000))
                    {
                        process.Kill();
                        process.WaitForExit();
                    }
                }
                else
                {
                    result.ExitCode = process.ExitCode;
                    lock (gate) result.Errors.Append(EngineCapabilities.LoaderError(result.ExitCode));
                    try
                    {
                        process.WaitForExit();
                    }
                    catch
                    {
                    }
                }
            }
            cancel.ThrowIfCancellationRequested();
            return result;
        }

        internal static string Quote(string path)
        {
            return "\"" + path + "\"";
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Trim().Length > 0) return lines[i].Trim();
            }
            return "";
        }

        internal static string Tail(string text, int length)
        {
            if (string.IsNullOrEmpty(text)) return "";
            return text.Length <= length ? text : text.Substring(text.Length - length);
        }

        private static void EnsureWritable(string root)
        {
            try
            {
                Directory.CreateDirectory(root);
                string probe = Path.Combine(root, ".basalt-write-" + Guid.NewGuid().ToString("N"));
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                }
                File.Delete(probe);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new SetupException(InstallFailureKind.Permission, SetupStage.Check,
                    "安装目录不可写：" + root, ex, ex.ToString(), null, 0, 0);
            }
            catch (IOException ex)
            {
                throw new SetupException(InstallFailureKind.DiskSpace, SetupStage.Check,
                    "安装目录无法写入：" + ex.Message, ex, ex.ToString(), null, 0, 0);
            }
        }

        private static bool IsTruthy(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            string text = value.Trim();
            return text == "1" || text.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
                text.Equals("on", StringComparison.OrdinalIgnoreCase);
        }

        private static void Step(Action<SetupProgressUpdate> progress, int step, string action,
            double? sub = null, string note = null, string component = null)
        {
            Emit(progress, step, action, component, sub, note, null, null, -1, -1, -1, false,
                false, false);
        }

        private static void Step(Action<SetupProgressUpdate> progress, int step, string action,
            double? sub, string note, string component, string source)
        {
            Emit(progress, step, action, component, sub, note, source, null, -1, -1, -1, false,
                false, false);
        }

        private static void Bytes(Action<SetupProgressUpdate> progress, int step, string action,
            string component, long received, long total, double speed, bool slow, string source)
        {
            Emit(progress, step, action, component, null, null, source, null, received, total,
                speed, slow, false, false);
        }

        private static void Waiting(Action<SetupProgressUpdate> progress, int step, string action,
            string waiting, string component)
        {
            Emit(progress, step, action, component, null, null, null, waiting, -1, -1, -1, false,
                false, false);
        }

        private static void Emit(Action<SetupProgressUpdate> progress, int step, string action,
            string component, double? sub, string note, string source, string waiting,
            long received, long total, double speed, bool slow, bool paused, bool failed)
        {
            if (progress == null) return;
            var update = new SetupProgressUpdate
            {
                Step = step,
                Action = action,
                Component = component,
                Received = received,
                Total = total,
                BytesPerSecond = speed,
                SubProgress = sub,
                Note = note,
                Source = source,
                Waiting = waiting,
                Slow = slow,
                Paused = paused,
                Failed = failed
            };
            try
            {
                progress(update);
            }
            catch
            {
            }
        }

        private static void DeleteDirectoryQuiet(string path)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
            }
            catch
            {
            }
        }

        private static int HttpStatusFromText(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            string[] codes = { "403", "404", "407", "429", "500", "502", "503", "504" };
            for (int i = 0; i < codes.Length; i++)
            {
                if (text.IndexOf("HTTP " + codes[i], StringComparison.OrdinalIgnoreCase) >= 0 ||
                    text.IndexOf("status code: " + codes[i], StringComparison.OrdinalIgnoreCase) >= 0 ||
                    text.IndexOf("(" + codes[i] + ")", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    int value;
                    int.TryParse(codes[i], out value);
                    return value;
                }
            }
            return 0;
        }
    }
}
