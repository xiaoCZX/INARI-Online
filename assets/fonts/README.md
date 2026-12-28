# Zpix（最像素）字体

- 文件：`zpix.ttf`（v3.3.0，字族名 `Zpix`，4,681,088 字节）
- 来源：https://github.com/SolidZORO/zpix-pixel-font （Release v3.3.0）
- 用途：`InariOnline.Mod` 的像素风 IMGUI 界面。运行时由 `PixelTheme` 用 `AddFontResourceExW(..., FR_PRIVATE)` 以进程私有方式加载，不写入系统字体目录、退出不残留。

## 授权（重要）

根据作者 README 的 "License and Pricing / 授权与价格"：

| 用途 | 费用 |
|---|---|
| 个人项目 | 免费 |
| 教育项目 | 免费 |
| 单个商业产品 | USD $1000 / RMB ¥7000 |
| 多个商业产品 | 联系作者 `solidzoro@live.com` |

> 本项目若以免费、非商业的个人模组形式发布，可按“个人项目免费”使用；**一旦涉及商业销售、付费订阅、内置广告等商业用途，必须向字体作者购买授权，或替换为可商用的像素字体**（例如 OFL 许可的像素中文字体）。替换字体后请同步修改 `PixelTheme.TryLoadZpixFont` 中的字族名或把新字体文件重命名为 `zpix.ttf`（字族名需匹配）。

分发模组时请随包附带本说明与字体原作者的授权信息。
