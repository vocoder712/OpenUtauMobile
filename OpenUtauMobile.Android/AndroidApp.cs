using System;
using Android.App;
using Android.Runtime;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace OpenUtauMobile.Android;

[Application]
public class AndroidApp : AvaloniaAndroidApplication<App>
{
    protected AndroidApp(IntPtr javaReference, JniHandleOwnership transfer)
        : base(javaReference, transfer)
    {
    }

    protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
    {
        // 基类及后续服务可能提前读取偏好，先确保路径已完成初始化。
        MainActivity.InitPathManager();
        AppBuilder configuredBuilder = base.CustomizeAppBuilder(builder);
        return MainActivity.ConfigureAppBuilder(configuredBuilder).AfterSetup(_ =>
        {
            // Android 下拉层与页面共享视觉根。列表内部处理完选项定位后，禁止请求继续滚动外层页面。
            Control.RequestBringIntoViewEvent.AddClassHandler<Popup>((popup, e) =>
            {
                if (popup.TemplatedParent is ComboBox)
                {
                    e.Handled = true;
                }
            }, RoutingStrategies.Bubble);
        });
    }
}
