# Basalt 控制台 · Ada 定制版

一个面向 Windows 的 Basalt 本地推理启动器/控制台，已按 **Basalt-Ada（sm_89）** 分支和本机环境定制。它是独立项目，不是 Basalt 官方客户端。

启动器只负责启动、停止、监控和配置 Basalt，不包含 Basalt 引擎源码、Python 运行环境或模型文件。

> 当前版本 `3.2.0`。安装包还没有代码签名，Windows 可能提示“未知发布者”，这不是安装失败。

## 定制说明：控制台自更新是有意关闭的

本仓库是基于 **Basalt-Ada（sm_89）** 分支的定制版控制台。以下行为是**设计决定，不是缺陷**，维护时请勿“修复”：

- **控制台不做主动自更新**（`LauncherUpdateChecker.Enabled = false`）。上游公开更新源发布的是未定制版本，一旦更新会把 sm_89 主卡规则、Ada 更新通道等全部还原，因此控制台联网自更新被有意停用。
- **引擎更新仍然可用**，但只指向 `KurrynDev13/Basalt-Ada`，只接受 `-ada` 构建；上游 Blackwell 包在下载前即被拒绝。
- 若日后确需恢复控制台自更新，**发布源必须指向本 fork，不能指回上游公开仓库**（`Autoramurp/basalt-control-panel`）。

## 3.2.0 更新内容（Ada 适配）

- **主卡放开**：sm_89（RTX 40 系，含 RTX 4060 Laptop）可作为主卡；不再要求 Blackwell sm_120。两张卡同时在位时 Blackwell 仍优先。
- **主副卡自由选择**：任何受支持的 NVIDIA 卡都能被设为主卡或副卡，架构不再作为硬性门槛；最终由引擎 `--gpu-plan` 预检决定，MXFP8 专家包仍按引擎限制只能用单卡。
- **按显存生成配置**：不再把 128K～1M 档原样写进 8GB 显卡。生成配置和启动配置会按显存钳制上下文（8GB → 8192），低显存 Qwen4 默认 `k8v4` + `kv-resident=20480`，保留 `drafter=mtp`/`spec`。主界面档位显示 `128K → 8K` 说明实际值。
- **更新通道改为 Basalt-Ada**：在线安装与引擎更新只指向 `KurrynDev13/Basalt-Ada`，只接受 `-ada` 版本；上游 Blackwell 包会在下载前被拒绝，避免 sm_89 内核被覆盖。
- **启动环境适配**：启动服务时把 `TEMP/TMP` 指向可写的 `<Basalt 根目录>\.tmp`（本机系统 TEMP 是只读 RAM 盘 `G:\Temp`），并沿用 venv 内 CUDA 13 的 cuBLAS/cudart 路径。
- **关闭控制台自更新**：启动器自身的公开更新源会覆盖这份 Ada 定制版，已停用；引擎更新仍可用。

## 适配范围

- **系统**：Windows 10/11 x64，需要 .NET Framework 4.8。
- **显卡**：NVIDIA Ada Lovelace（sm_89，RTX 40 系）为定制目标；Blackwell（sm_120，RTX 50 系）也可作为主卡。实际可用性取决于模型、显存、上下文和启动前预检。
- **不支持**：AMD / Intel 显卡作为推理卡、macOS、Linux。

## 功能

- 启动 / 停止 Basalt 服务，监控显存、内存、专家数量、上下文占用和解码/预填充速度
- 128K / 192K / 256K / 384K / 512K / 768K / 1M 七档上下文切换，主界面与配置向导共用同一组预设和配置文件
- 配置向导内置中文 / English 切换
- 配置向导与主界面始终跟随 Windows 系统缩放，并按屏幕可用空间限制实际比例，不提供手动缩放设置。

| 档位 | 配置文件 | 最大 token |
| --- | --- | --- |
| 128K | `basalt_config_128k.json` | 131,072 |
| 192K | `basalt_config_192k.json` | 196,608 |
| 256K | `basalt_config_256k.json` | 262,144 |
| 384K | `basalt_config_384k.json` | 393,216 |
| 512K（默认） | `basalt_config.json` | 524,288 |
| 768K | `basalt_config_768k.json` | 786,432 |
| 1M | `basalt_config_1m.json` | 1,048,576 |
- 从 `models` 目录识别可用的 `.basalt` 模型
- 多显卡配置：支持主显卡、副显卡和停用角色，保存前检查模型与 GPU 约束
- 首次启动配置向导：选择本地 Basalt 目录，或从 Basalt-Ada Release 在线安装运行时
- 自动检查 `bin\basalt.exe`、`serve`、Python 环境（`.venv` 或 `.basalt-runtime`）、配置和模型；同模型只补齐缺失配置、保留有效调优；换模型时备份 `.previous-*` 后按新模型重建
- 模型库内置官方目录与社区目录：官方页保留 12 个可下载的主目录包，社区页列出 7 个第三方 Basalt v2 构建；社区包不属于官方发布，下载前请自行确认来源、许可和安全风险
- 按模型架构自动校正 `kv`、`vision`、`prefill`、专家常驻/文件映射和草稿参数，避免换模型后被引擎拒绝
- Agent 配置查看与复制
- 在 GUI 内检查并安装 Basalt-Ada 更新（只接受 `-ada` 构建，不装上游 Blackwell 包）
- 控制台自身不联网自更新，避免被上游版本覆盖这份 Ada 定制版
- 可选的“启动时打开 Web UI”开关
- 自动寻找 Basalt 根目录；找不到时打开配置向导

## 运行前提

- Windows 10/11 x64，.NET Framework 4.8。
- 主卡支持 NVIDIA Ada Lovelace（sm_89，RTX 40 系）与 Blackwell（sm_120，RTX 50 系）；当前界面提供主卡 + 副卡两个角色，角色可自由指派，不再按架构硬拦。实际显存、模型和上下文组合以启动前 `--gpu-plan` 预检为准。
- 8GB 显卡（例如 RTX 4060 Laptop）会自动把预设上下文钳制到 8192，并采用 `k8v4` + `kv-resident=20480`，避免专家被挤到 SSD。
- 不需要用户单独安装 Python 或 CUDA Toolkit。配置向导支持 Python 3.12 及以上 x64，优先复用兼容环境，需要下载解释器时默认使用 Python 3.13。向导会检查服务依赖和 CUDA 运行库（`nvidia-cuda-runtime` / `nvidia-cublas`）；如果目录已有可用 `.venv` 也可以直接使用。
- 首次在线安装默认优先使用国内镜像；镜像不可用时回退 GitHub、PyPI、python.org 等官方源。

## 最简单的手动配置

1. 下载 Basalt Windows x64 压缩包并解压到任意目录，例如 `D:\Basalt`。确认目录里能看到 `bin\basalt.exe`。
   如果解压后多了一层文件夹，选择里面包含 `bin\basalt.exe` 的那一层。
2. 把下载好的 `.basalt` 模型文件放进 `D:\Basalt\models`。没有 `models` 文件夹就新建一个；Windows 下 `Models` 也可以。
3. 双击 `Basalt控制台.exe`。首次启动会自动打开“配置向导”。没有手动选择过目录时，默认使用 `D:\Basalt`；如果本机没有 D 盘，会回退到 `%LOCALAPPDATA%\Basalt`。
4. 在“运行环境”里选择刚解压的目录；模型会自动出现在“模型”列表里。
5. 如果目录没有 `.venv`，点“安装 Python 环境”；完成后选择上下文，点“保存配置”。缺失的 `basalt_config*.json` 会自动生成；同模型保留已有调优，换模型会先备份再重建。
6. 回到主界面，点“启动服务”。

目录结构应该是这样：

```text
D:\Basalt\
  bin\basalt.exe
  serve\
  models\
    Qwen4-35B-A3B-NVFP4.basalt
```

启动器不会复制、移动或修改模型文件，只读取 `models` 目录。只有扩展名为 `.basalt` 且通过 `BASALTMF` 文件头校验的模型才会显示；无效文件不会出现在列表里。首次创建或安装运行环境时会自动创建 `models` 文件夹；如果目录里已有 `Models`，则沿用现有目录。

### 也可以在线安装运行环境

如果没有本地 Basalt 压缩包，可以在配置向导里选择目标目录，点“立即在线配置”。启动器会从 **Basalt-Ada** 的 Release 下载 Windows x64 运行时并校验 SHA-256，模型仍然需要按上面的方式放进 `models`。

在已有完整引擎的目录中，“修复 / 更新环境”会检查 Python、固定版本依赖及 CUDA，必要时新建托管环境，保留用户的 .venv。向导会运行 `basalt.exe --version` 验证引擎。若确认 `bin` 中的 CUDA 13 DLL 与可用运行库冲突，修复会将冲突文件保存在 `.basalt-runtime/dll-backups/`，失败时尝试还原。引擎版本更新请使用主界面的在线更新功能。

在线更新会替换 `bin`、`serve`、`data` 等运行时文件，不会修改 `models` 文件夹、已有模型文件或 `basalt_config*.json` 配置；更新 `data` 时会保留新包中不存在的用户 profile 文件。更新包下载后会校验 SHA-256，解压时会拒绝包含 `../` 等路径穿越条目的 ZIP。**只接受 `-ada` 版本**：上游 Blackwell 包会在下载前被拒绝，防止 sm_89 内核被覆盖。安装成功后根目录写入 `.basalt-build` 记录构建号，下次检查即可精确比较 Ada 版本号。

> 首次安装和更新默认优先国内镜像；镜像不可用时会回退 GitHub、PyPI / python.org。若仍然无法访问，请使用手动 ZIP + 本地 `.venv`，或配置可用的网络代理。

Basalt-Ada Release 下载地址：<https://github.com/KurrynDev13/Basalt-Ada/releases>

### 本机环境说明

针对 `D:\JohnsonProgram\basalt` 这套环境：
- 引擎 `v0.7.2`（Ada 分支），模型 `Qwen4-35B-A3B-abliterated-NVFP4.basalt`，端口 `8081`；
- Python 位于 `.basalt-runtime/v1-130deaf820714efe/Scripts/python.exe`，CUDA 13 运行库在 venv 的 `nvidia/cu13/bin/x86_64`；
- 系统 `TEMP` 指向只读 RAM 盘 `G:\Temp`，控制台运行前会把它重定向到可写目录，启动的子进程继承 `<Basalt 根目录>\.tmp`；
- 控制台生成的实际启动配置为 `.basalt-launch.json`，本机应当是 `max-context=8192`、`kv=k8v4`、`kv-resident=20480`、`drafter=mtp`、`spec=8`。

### 控制台放在哪里

控制台可以放在 Basalt 根目录，也可以放在任意目录。启动器会按以下顺序寻找：

1. 自己所在目录是否存在 `bin\basalt.exe`
2. `launcher_paths.ini` 中记录的 Basalt 根目录
3. 同级目录中的 `Basalt` 文件夹
4. 打开配置向导，让用户选择或在线安装

选择成功后，路径会写入启动器同目录的 `launcher_paths.ini`（目录只读时回退到 `%LOCALAPPDATA%\Basalt`），下次直接使用。要更换目录，点主界面的“配置向导”即可。

模型下载入口：

- 官方 Basalt 目录：<https://huggingface.co/jesdga>
- 社区模型页：<https://huggingface.co/models?search=Basalt>
- ModelScope：<https://www.modelscope.cn/models>

内置下载器包含 12 个官方主目录包和 7 个社区包；每一条都固定 revision、文件名、字节数和 Hugging Face LFS SHA-256，只扫描用户选定 Basalt 根目录下的 `models` 文件夹。社区包由第三方发布，控制台不代表其授权、安全对齐或回答质量；模型发布者与来源链接保留在模型库卡片中。

本控制台当前只声明支持 Windows x64 和 NVIDIA 主 GPU；上游 Basalt 支持的其他平台不等于本控制台已支持。

## 构建

需要 Windows 和 .NET Framework 4.8（Windows 10/11 通常已自带）。如果系统 `TEMP` 不可写（例如指向只读 RAM 盘），`build.ps1` 会自动改用仓库下的 `.tmp` 作为编译临时目录。

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

输出：

```text
Basalt控制台.exe
```

## 生成 Windows 安装包

安装包使用 Inno Setup 6 构建，只包含启动器、README、许可和文档，不包含 Basalt 引擎、Python 环境或模型。安装完成后首次启动仍会打开配置向导，由向导安装运行时并选择模型目录。

前提：已安装 [Inno Setup 6](https://jrsoftware.org/isinfo.php)，或把 `ISCC.exe` 加入 `PATH`。本机默认查找 `%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe` 和 `Program Files` 下的安装目录。

```powershell
powershell -ExecutionPolicy Bypass -File .\build-installer.ps1
```

输出：

```text
dist\BasaltControlPanel-Setup-3.2.0.exe
dist\SHA256SUMS.txt
```

安装包行为：

- 按当前用户安装到 `%LOCALAPPDATA%\Programs\BasaltControlPanel`，不触发 UAC，不需要管理员权限。
- 创建开始菜单快捷方式；桌面快捷方式为可选项。
- 安装前检查 .NET Framework 4.8；缺少时给出提示并中止。
- 卸载器只删除安装目录内的启动器和文档，不删除用户选择的 Basalt 运行时目录、模型、配置或用户数据。
- 安装包未做代码签名，Windows SmartScreen 可能显示“未知发布者”；这是当前发布边界，不是安装失败。

> 安装包不会把 34.4GB 模型或约 272MB 引擎打进安装程序。用户仍需有可用的 NVIDIA 驱动，并在首次向导中准备运行时和模型；在线安装需要访问 GitHub、PyPI 和 python.org。

## 仓库边界

本仓库**不包含**：

- `bin/`：Basalt 引擎二进制
- `serve/`、`.venv/`：Basalt 的 Python 服务与虚拟环境
- `models/`、`*.basalt`：模型权重
- `cache/`、日志和用户配置
- 上游 Basalt 的源码与文档

这些内容应从 Basalt-Ada / 上游 Basalt 的 Release 获取，或使用用户自己的本地文件。

## 后续计划

- 控制台自更新：本定制版有意保持关闭（见上文“定制说明”），不属于待办；如日后恢复，发布源必须指向本 fork
- 代码签名和安装包自动发布（当前可本地生成安装包，但未签名）
- 更细的模型兼容性提示（显存、上下文、量化格式）

## 许可

本项目使用 MIT License，详见 [LICENSE](LICENSE)。

Basalt 上游项目及其第三方组件使用各自许可，详见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

本项目与 Basalt 官方无隶属关系；Basalt 名称和图标归上游项目所有。开源控制台、下载模型权重、随安装包再分发权重是三种不同场景；本次没有逐份审查社区模型授权，也没有验证社区修改后的回答质量。

