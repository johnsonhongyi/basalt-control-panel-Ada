# Basalt 控制台 3.2.0 · Ada 定制版

发布日期：2026-12-12

## 更新内容

本次把控制台从上游 Blackwell 路线切换到本机使用的 Basalt-Ada（sm_89）路线，并修复主卡判定和 8GB 显卡的配置生成问题。

- **主卡不再要求 Blackwell**：sm_89（RTX 40 系，含 RTX 4060 Laptop）现在是可用的主卡；Blackwell 与 Ada 同时在位时仍优先 Blackwell。错误提示改为“需要 Ada (sm_89) 或更高”，显卡行显示具体的 `Ada` / `Blackwell` 架构标签。
- **主副卡自由指派**：任何受支持的 NVIDIA 卡都可以设为主卡或副卡，不再用架构做硬性拦截；是否真的能跑由启动前 `--gpu-plan` 预检决定。MXFP8 专家包仍按引擎限制只使用单卡。
- **8GB 配置适配**：预设和启动配置按显卡显存钳制上下文（8GB → 8192），低显存 Qwen4 使用 `k8v4` + `kv-resident=20480`，并保留 `drafter=mtp` / `spec=8`。控制台档位显示 `128K → 8K`，不再写出 131K/nvfp4 这种会把专家挤到 SSD 的配置。
- **更新通道改为 Basalt-Ada**：在线安装和引擎更新均指向 `KurrynDev13/Basalt-Ada`，只接受 `-ada` 版本；上游 Blackwell 包在下载前被拒绝。安装后写入 `.basalt-build`，后续可精确比较 Ada 构建号。未提供构建号时仍可手动安装最新 Ada 构建，便于从误装的 Blackwell 包恢复。
- **启动环境适配**：控制台启动时把不可写的系统 TEMP 重定向到可写目录，并给服务子进程设置 `<Basalt 根目录>\.tmp`；CUDA 13 运行库路径继续从 venv 自动发现。`build.ps1` 也支持只读 TEMP。
- **控制台自更新关闭**：公开更新源会覆盖这份 Ada 定制版，已停用，避免主卡规则被还原。

## 验证

- 测试套件覆盖 Ada 主卡判定、8GB 配置生成、Ada 版本比较和上游包拒绝，全部通过。
- 使用控制台生成的 `.basalt-launch.json` 实际启动服务：`kv-resident=20480 kv=k8v4 drafter=mtp ctx=8192 spec=8`，8081 端口返回模型列表，短对话请求正常完成。

## 适配范围

- **系统**：Windows 10/11 x64，需要 .NET Framework 4.8。
- **显卡**：NVIDIA Ada Lovelace（sm_89，RTX 40 系）为定制目标；Blackwell（sm_120，RTX 50 系）也可用作主卡。
- **不支持**：AMD / Intel 显卡作为推理卡、macOS、Linux。
