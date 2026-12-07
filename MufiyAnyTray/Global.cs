// ============================================================================
// 全局类型别名
//
// 本项目不用 WinForms 设计器，但仍统一在这里把「Mufiy 与 System.Drawing 同名」
// 的类型指向 Mufiy 版本，避免源文件里反复写命名空间：
//   · Image / Bitmap 等绘图类型在 Mufiy.Drawing 下，与 System.Drawing 同名；
//   · Window / NotifyIcon / TrayMenu / Label / Button 在 Mufiy 或其子命名空间下。
//
// 注意：Point / Size / Rectangle / Color 沿用 System.Drawing（跨平台基础类型），
// 只有 Timer 不在这里起别名——它和 System.Threading.Timer 同名，用到时写全名。
// ============================================================================

global using Button = Mufiy.Controls.Button;
global using CornerRadius = Mufiy.Drawing.CornerRadius;
global using Image = Mufiy.Drawing.Image;
global using Label = Mufiy.Controls.Label;
global using MessageBox = Mufiy.Dialogs.MessageBox;
global using NotifyIcon = Mufiy.Controls.NotifyIcon;
global using TrayMenu = Mufiy.Controls.TrayMenu;
global using TrayMenuItem = Mufiy.Controls.TrayMenuItem;
global using Window = Mufiy.Window;
