virgo
=====
Windows 平台的虚拟桌面管理器


<p align="right">
        <a href="readme_en.md">
                <img src="https://img.shields.io/badge/README-English-blue?style=for-the-badge" alt="English README">
        </a>
</p>


特性：
- 极度省资源，可执行文件体积小于 24 KB，运行时内存占用低于 1 MB
- 默认提供 4 个虚拟桌面（需要更多时可修改常量后重新编译）
- 托盘图标上显示当前所在桌面的编号
- 每台显示器保存各自的活动桌面，多显示器保持互不干扰
- 单显示器切换桌面时不会再被强制跳回桌面 1，保持当前桌面不变
- 默认支持最多 8 台显示器（常量 `MAX_MONITORS` 可按需调整后重新编译）
- 托盘菜单可切换任务栏展示行为，并可打开热键配置窗口

热键说明（优先识别鼠标所在显示器，若失败则回退至当前焦点窗口的显示器）：

        ALT + 1..4             -> 将当前显示器切换到桌面 1..4
        CTRL + 1..4            -> 将活动窗口移动到所在显示器的桌面 1..4
        ALT + CTRL + SHIFT + Q -> 退出程序
        ALT + CTRL + SHIFT + S -> 开启/停止处理其他热键

热键可自定义：右键单击托盘图标 -> **Configure hotkeys...** -> 点选对应按钮后按下新的组合键。若热键冲突，程序会提示重新设置，直到注册成功。

托盘菜单：

- **Show windows from all desktops**：勾选后所有桌面的窗口都会以最小化形式显示在任务栏，点击其他桌面窗口会自动切换到对应桌面；取消勾选则仅展示当前桌面的窗口。
- **Configure hotkeys...**：打开热键配置窗口。
- **Exit**：退出程序。

托盘图标会显示例如 “1/2” 这样的内容，表示每个显示器当前所处的桌面编号。

配置文件：

- 程序会在可执行文件所在目录创建/读取 `virgo.cfg`，用于保存热键和“Show windows from all desktops”开关。
- 启动时自动加载配置，使用托盘菜单或热键配置窗口修改设置后会立即写回。
- 删除该文件即可恢复默认热键与任务栏行为。

编译方法：

        git clone https://gitee.com/liuweig/virgo
        cd virgo
        make

如果缺少 gcc/make，可按以下步骤安装编译环境并完成构建：

1. 访问 http://msys2.github.io/ 下载并安装 MSYS2。
2. 打开 MSYS2 shell，使用 pacman 安装 mingw-w64-i686-gcc 与 mingw-w64-i686-make。

```pacman -S mingw-w64-i686-gcc```

```pacman -S mingw-w64-i686-make```

3. 将 `C:\msys32\mingw32\bin\mingw32-make.exe` 重命名为 `make.exe`。
4. 配置环境变量后，进入 virgo 目录执行 `make` 即可完成编译。
