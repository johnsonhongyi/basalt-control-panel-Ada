using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;

namespace BasaltLauncher
{
    internal static class UiLanguage
    {
        public static bool English;

        private static readonly Dictionary<string, string> ZhToEn =
            new Dictionary<string, string>(StringComparer.Ordinal)
        {
            { "Basalt 控制台", "Basalt Console" },
            { "配置 Basalt", "Set up Basalt" },
            { "Qwen4-35B-A3B   ·   NVFP4   ·   本地推理",
              "Qwen4-35B-A3B   ·   NVFP4   ·   Local inference" },
            { "模型已卸载 · 下次请求会自动加载模型。",
              "Model unloaded · it will load automatically on the next request." },
            { "解码", "DECODE" },
            { "预填充", "PREFILL" },
            { "显存", "VRAM" },
            { "内存", "RAM" },
            { "专家", "EXPERTS" },
            { "上下文", "Context" },
            { "上下文占用", "CONTEXT USED" },
            { "上下文窗口", "CONTEXT WINDOW" },
            { "端口", "PORT" },
            { "启动时打开 Web UI", "Open Web UI on start" },
            { "启动服务", "Start service" },
            { "停止服务", "Stop service" },
            { "服务已启动", "Service running" },
            { "Agent 配置", "Agent settings" },
            { "打开 Web UI", "Open Web UI" },
            { "打开日志", "Open log" },
            { "运行日志", "Run log" },
            { "软件更新", "Software update" },
            { "Basalt 检查更新", "Basalt: check updates" },
            { "检查更新", "Check updates" },
            { "配置向导", "Setup wizard" },
            { "性能调优", "Performance tuning" },
            { "切换模型   ›", "Switch model   ›" },
            { "运行环境", "Runtime" },
            { "模型", "Model" },
            { "先选一个固定目录，放入官方 ZIP 或解压后的目录；也可以直接在线配置。",
              "Pick a permanent folder, put the official ZIP or extracted files in it, or install online." },
            { "手动配置说明", "Manual setup guide" },
            { "手动配置说明  ›", "Manual setup guide  ›" },
            { "选择目录…", "Choose folder…" },
            { "修复 / 更新环境", "Repair / update runtime" },
            { "配置文件", "Config files" },
            { "立即在线配置", "Install online" },
            { "解压本地包并配置", "Extract local ZIP" },
            { "已检测到 ZIP，点左侧按钮解压",
              "ZIP found; use the button on the left." },
            { "正在解压本地 Basalt 安装包…",
              "Extracting the local Basalt ZIP…" },
            { "重新检查", "Recheck" },
            { "打开目录", "Open folder" },
            { "正在扫描模型…", "Scanning models…" },
            { "没有可用模型，请先放进 models 文件夹",
              "No usable model. Put a .basalt file in the models folder first." },
            { "Hugging Face  ›", "Hugging Face  ›" },
            { "ModelScope  ›", "ModelScope  ›" },
            { "开源 ", "Open " },
            { "Ada 下载：github.com/KurrynDev13/Basalt-Ada/releases  ›",
              "Ada download: github.com/KurrynDev13/Basalt-Ada/releases  ›" },
            { ".venv（可选）", ".venv (optional)" },
            { "✓ 3 个上下文配置", "✓ 3 context configs" },
            { "△ 将生成 3 个配置", "△ 3 configs will be created" },
            { "请选择有效目录，或立即在线配置。",
              "Choose a valid folder, or install online." },
            { "保存时会补齐缺失的上下文配置",
              "Missing context configs will be added on save." },
            { "选择运行目录后，这里会自动读取 models 文件夹。",
              "Choose the runtime folder to scan the models folder automatically." },
            { "△ models 里有 .basalt 文件，但没有通过 Basalt v2 文件头校验。",
              "△ The models folder has .basalt files, but none passed the Basalt v2 header check." },
            { "△ 还没有模型。请把 .basalt 放到：",
              "△ No model yet. Put a .basalt file in: " },
            { "修复环境会保留模型和模型配置。",
              "Runtime repair keeps models and settings." },
            { "支持 Basalt 模型；可下载 Qwen4-35B-A3B-NVFP4 / MXFP8 等文件，放入 models 文件夹。",
              "Supports Basalt models; add Qwen4-35B-A3B-NVFP4 / MXFP8 or other files to models." },
            { "未找到可用模型", "No usable model found" },
            { "重新扫描", "Rescan" },
            { "打开模型文件夹", "Open models folder" },
            { "模型库", "Model library" },
            { "下载模型", "Download model" },
            { "暂停下载", "Pause download" },
            { "暂停", "Pause" },
            { "停止下载", "Stop download" },
            { "取消下载", "Cancel download" },
            { "继续下载", "Resume download" },
            { "正在停止下载…", "Stopping download…" },
            { "正在取消下载…", "Cancelling download…" },
            { "下载已停止，可以稍后继续。", "Download stopped; resume later." },
            { "已取消下载，临时文件已删除。", "Download cancelled; temporary file removed." },
            { "已暂停", "Paused" },
            { "128K–1M；512K 推荐；1M 需要更多内存。",
              "128K–1M; 512K recommended; 1M needs more memory." },
            { "128–1024K；上限 1M。", "128–1024K; maximum 1M." },
            { "取消", "Cancel" },
            { "保存配置", "Save" },
            { "已有配置文件不会被覆盖；只补齐缺失项。",
              "Existing configs are kept; only missing files are added." },
            { "保存目录后，可再次打开向导补齐环境或模型。",
              "Save the folder now; reopen setup later to add the runtime or model." },
            { "已取消配置向导，保持原配置不变。",
              "Setup cancelled; the existing configuration is unchanged." }
        };

        private static readonly Dictionary<string, string> EnToZh =
            new Dictionary<string, string>(StringComparer.Ordinal);

        static UiLanguage()
        {
            foreach (KeyValuePair<string, string> pair in ZhToEn)
            {
                if (!EnToZh.ContainsKey(pair.Value))
                {
                    EnToZh[pair.Value] = pair.Key;
                }
            }
        }

        public static string T(string chinese, string english)
        {
            return English ? english : chinese;
        }

        public static string Clamp(string chinese)
        {
            if (!English)
            {
                return chinese;
            }
            string value;
            return ZhToEn.TryGetValue(chinese, out value) ? value : chinese;
        }

        public static void Apply(Control root)
        {
            if (root == null)
            {
                return;
            }
            TranslateOne(root);
            foreach (Control child in root.Controls)
            {
                Apply(child);
            }
        }

        private static void TranslateOne(Control control)
        {
            if (control is TextBox)
            {
                return;
            }
            string text = control.Text;
            if (string.IsNullOrEmpty(text))
            {
                return;
            }
            string translated;
            if (English && ZhToEn.TryGetValue(text, out translated))
            {
                control.Text = translated;
            }
            else if (!English && EnToZh.TryGetValue(text, out translated))
            {
                control.Text = translated;
            }
        }

        public static void Save(string prefsPath)
        {
            try
            {
                var lines = new List<string>();
                if (File.Exists(prefsPath))
                {
                    foreach (string raw in File.ReadAllLines(prefsPath))
                    {
                        if (!raw.TrimStart().StartsWith("language=",
                                StringComparison.OrdinalIgnoreCase))
                        {
                            lines.Add(raw);
                        }
                    }
                }
                lines.Add("language=" + (English ? "en" : "zh"));
                File.WriteAllLines(prefsPath, lines.ToArray());
            }
            catch
            {
            }
        }
    }
}
