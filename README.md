# Chrome Tab Inserter

在 Chrome 鼠标悬停到**任意两个标签页之间的接缝**时，自动显示一条引导线并伸出一个 **`+` 插入新标签页按钮**，点击即可精准在两个标签页之间新建标签页。

## 特性

- **同时支持原生垂直标签页 & 经典水平标签页**：自动识别布局方向、左右停靠位置，并动态跟踪垂直标签栏的宽度缩放与折叠/展开状态。
- **垂直标签页无缝触发**：鼠标在垂直标签栏内上下移动时无缝吸附到最近接缝，无盲区闪烁；拖拽标签排序时自动隐藏。
- **保留标签组归属**：在同一个 Tab Group 内两个标签页之间插入时，新标签页自动加入该组；在组边界插入时保持组外。
- **零侵入 & 低开销架构**：采用原生 COM UIA3 沿 Browser Views 脊柱路径读取标签栏（不触碰网页内容、不触发网页无障碍树），纯事件驱动刷新 + 视口剪枝，搭配无焦点透明悬浮窗与极简 Chrome MV3 扩展。
- **后台静默插入**：左键点击 `+` 新建并切换过去；`Ctrl + 左键` 或 **中键**点击 `+` 在后台静默插入。

---

## 目录结构

- `extension/` — Chrome MV3 伴侣扩展（通过本地 `ws://127.0.0.1:17325` 与悬浮程序通信）
- `overlay/` — Windows 悬浮程序（.NET 8 WPF，无外部 NuGet 依赖）

---

## 快速开始

### 1. 加载 Chrome 伴侣扩展
1. 打开 Chrome，地址栏输入 `chrome://extensions/`
2. 打开右上角 **开发者模式**
3. 点击 **加载未打包的扩展程序**，选择 `extension` 目录

### 2. 编译并运行悬浮程序
需要安装 [.NET 8 Desktop Runtime / SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows）。

```powershell
dotnet build overlay\ChromeTabInserter.csproj -c Release
```

运行生成的：
```
overlay\bin\Release\net8.0-windows\ChromeTabInserter.exe
```

启动后程序会常驻在 Windows **系统托盘**（蓝色 `+` 图标）：
- 引导线为**蓝色**表示扩展已连接，**琥珀色**表示尚未连接扩展
- 右键托盘图标可**暂停/启用**、**立即刷新标签栏缓存**或**退出**

---

## 许可证

本项目基于 [MIT License](LICENSE) 开源。
