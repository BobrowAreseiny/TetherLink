using Android.App;
using Android.Content.PM;
using Android.OS;

namespace ProxyBridge.Android;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public class MainActivity : MauiAppCompatActivity
{
	// Прокси живёт в foreground-сервисе и НЕ останавливается при закрытии приложения:
	// пользователь может убрать его из недавних, а ноутбук должен остаться
	// в сети. Остановка — кольцом в приложении или кнопкой «Стоп» в уведомлении.
}
