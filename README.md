# DllTrace

分析 Windows exe 程序的 DLL 依赖关系，并导出一个**在任何同代 Windows 机器上都能直接运行**的精简目录。

> 拖入一个 exe → 自动递归解析全部直接/间接依赖（含延迟加载）→ 一键导出「主程序 + 全部非系统 DLL」→ 得到免装运行库的可运行目录与 manifest.txt 依赖清单。

## 功能特性

- **深度依赖解析**：手写 PE 解析器（DOS 头 → PE 签名 → COFF → OptionalHeader → 数据目录），覆盖静态导入与延迟加载导入，BFS 逐层递归构建依赖闭包
- **架构识别**：自动识别 exe 与每个 DLL 的位数（x86 / x64 / ARM64），发现架构不匹配时红色预警
- **系统组件判定（仅认 Windows 原生自带）**：
  - API Set 虚拟 DLL（`api-ms-*` / `ext-ms-*`）与 KnownDLLs 注册表
  - WinSxS 组件仓库探测（部分系统组件仅存在于仓库，运行时按需投影）
  - 可再分发包运行库命名模式（`mfc*` / `msvcp*` / `msvcr*` / `vcruntime*` / `d3dx*` 等）——VC++/MFC 运行库**不算**系统组件
  - 版本资源厂商校验：后续安装进 System32 的非微软 DLL（驱动、软件附带组件）一律按应用/第三方对待
- **按需加载组件知识库**：`PdmUtilities.dll`、`HvsiFileTrust.dll` 等"导入表登记但磁盘无文件"的 Windows 按需组件自动归类，不计入缺失统计、不触发导出警告
- **最小集导出**：只复制非系统 DLL（含运行库与延迟加载依赖），系统组件由目标 Windows 自带——目标机器无需预装任何运行库
- **筛选与统计联动**：状态 / 类型 / 启动性 / 关键词多维组合筛选，顶部统计卡片与导出范围实时一致
- **完整导出选项**：排除系统 DLL、同时复制主程序、manifest.txt 依赖清单（含逐项字段与完整性校验）
- **内置自检**：31 项断言覆盖 PE 解析、分类判定与导出语义

## 界面

WinForms 手写 UI，支持拖拽分析：将 exe 拖入窗口即自动开始分析；结果表格按颜色区分状态（红=缺失、橙=架构不匹配、灰=系统/按需组件），支持列排序、右键菜单（打开文件夹、复制路径、忽略缺失项）。

## 从源码构建

环境要求：.NET 9 SDK（Windows）

```bash
# 构建
dotnet build DllTrace.sln

# 运行自检 (31 项断言)
dotnet run --project DllTrace.CliTest -- --selftest

# 发布 (推荐: 自包含单文件, 目标机无需安装 .NET)
cd DllTrace
publish.bat standalone   # 或 light / both, 产物输出到 DllTrace/publish/
```

发布产物：standalone 约 47MB（自包含）；framework-dependent 约 420KB（目标机需 .NET 9 Desktop Runtime）。

## 使用方法

1. 运行 `DllTrace.exe`，将 exe 拖入窗口（或点击选择文件）
2. 等待分析完成，通过筛选查看依赖构成
3. 默认已勾选「排除系统 DLL + 最小集 + 同时复制主程序」，直接点「导出筛选结果」
4. 得到可直接运行的目录 + `manifest.txt` 依赖清单

命令行辅助（无界面冒烟测试）：

```bash
dotnet run --project DllTrace.CliTest -- <目标exe> [导出目录] [排除系统:true/false] [最小集:true/false]
```

## 手动验证

`验证样例/` 提供一套已知答案的验证包：

```bash
python 验证样例/make_fixture.py   # 生成验证程序.exe 与样例文件
```

- `验证程序.exe`：手工构造的 PE32+，静态导入 KERNEL32 / USER32 / GHOSTMODULE.dll（故意不存在），延迟导入 BARDELAY.dll——预期依赖总数 244、缺失 2
- `预期结果.txt`：标准答案，供人工比对

## 项目结构

```
DllTrace/
├── DllTrace/                 # 主程序 (WinForms)
│   ├── src/Core/             #   PE 解析 / 依赖解析 / 系统信息判定
│   ├── src/Export/           #   DLL 导出器 / manifest 清单
│   └── src/UI/               #   主界面
├── DllTrace.CliTest/         # 无头冒烟测试 + 自检
├── docs/                     # 使用说明书 / 开发文档 / 发布方案 / 设计文件
├── assets/                   # 图标源图与生成脚本
└── 验证样例/                 # 已知答案的手动验证包
```

## 文档

- 使用说明书（面向使用者）：[docs/DllTrace使用说明书.md](docs/DllTrace使用说明书.md)
- **开发文档**（面向开发者，含架构/接口/术语表）：[docs/开发文档.md](docs/开发文档.md)
- 发布方案：[docs/发布方案.md](docs/发布方案.md)

## 已知限制（静态分析边界）

- 通过 `LoadLibrary` 运行时动态加载、未写入导入表的依赖无法被发现
- 不模拟 SxS 清单重定向与 `.local` 重定向
- 依赖搜索顺序简化为「应用目录 → 对应位数系统目录 → PATH」

详见 `docs/DllTrace使用说明书.md`。

## 许可证

[MIT](LICENSE) © 2026 ZhaoRuiSSS
