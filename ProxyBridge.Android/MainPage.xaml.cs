using System.ComponentModel;
using ProxyBridge.Android.ViewModels;

namespace ProxyBridge.Android;

public partial class MainPage : ContentPage
{
	private readonly ProxyViewModel _viewModel = new();
	private bool _introPlayed;
	private string _lastAddress;

	public MainPage()
	{
		InitializeComponent();
		BindingContext = _viewModel;
		_lastAddress = _viewModel.ClientAddress;
		_viewModel.PropertyChanged += OnViewModelPropertyChanged;
	}

	protected override void OnAppearing()
	{
		base.OnAppearing();
		_viewModel.Refresh();
		_viewModel.StartUiTimer();
		PlayIntro();
	}

	protected override void OnDisappearing()
	{
		base.OnDisappearing();
		_viewModel.StopUiTimer();
	}

	/// <summary>
	/// Микроанимации: подсказка под кольцом мягко проявляется,
	/// чип адреса подпрыгивает только когда адрес действительно изменился.
	/// </summary>
	private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		switch (e.PropertyName)
		{
			case nameof(ProxyViewModel.DetailText):
				AnimateDetail();
				break;

			case nameof(ProxyViewModel.ClientAddress):
				var address = _viewModel.ClientAddress;
				if (string.Equals(address, _lastAddress, StringComparison.Ordinal)) return;
				_lastAddress = address;
				AnimateChip(ClientChip);
				break;
		}
	}

	/// <summary>
	/// Появление экрана: шапка, кольцо и карточки выезжают по очереди.
	/// </summary>
	private async void PlayIntro()
	{
		if (_introPlayed) return;
		_introPlayed = true;

		HeaderBar.Opacity = 0;
		HeaderBar.TranslationY = -10;
		PowerRing.Opacity = 0;
		PowerRing.Scale = 0.94;
		PrepareCard(NotebookCard, 12);
		PrepareCard(TrafficCard, 16);
		PrepareCard(SettingsCard, 20);
		PrepareCard(LogCard, 24);

		await Task.Delay(30);

		await Task.WhenAll(
			HeaderBar.FadeToAsync(1, 260, Easing.CubicOut),
			HeaderBar.TranslateToAsync(0, 0, 260, Easing.CubicOut));

		await Task.WhenAll(
			PowerRing.FadeToAsync(1, 340, Easing.CubicOut),
			PowerRing.ScaleToAsync(1, 420, Easing.SpringOut));

		await Task.WhenAll(
			RevealCard(NotebookCard, 0),
			RevealCard(TrafficCard, 70),
			RevealCard(SettingsCard, 140),
			RevealCard(LogCard, 210));
	}

	private static void PrepareCard(VisualElement card, double offsetY)
	{
		card.Opacity = 0;
		card.TranslationY = offsetY;
	}

	private static async Task RevealCard(VisualElement card, int delayMs)
	{
		if (delayMs > 0)
			await Task.Delay(delayMs);

		await Task.WhenAll(
			card.FadeToAsync(1, 260, Easing.CubicOut),
			card.TranslateToAsync(0, 0, 300, Easing.CubicOut));
	}

	private async void AnimateDetail()
	{
		DetailLabel.CancelAnimations();
		DetailLabel.Opacity = 0.45;
		DetailLabel.TranslationY = 4;

		await Task.WhenAll(
			DetailLabel.FadeToAsync(1, 200, Easing.CubicOut),
			DetailLabel.TranslateToAsync(0, 0, 240, Easing.CubicOut));
	}

	private async void AnimateChip(VisualElement chip)
	{
		chip.CancelAnimations();
		chip.Scale = 1;

		await chip.ScaleToAsync(1.06, 110, Easing.CubicOut);
		await chip.ScaleToAsync(1, 160, Easing.CubicInOut);
	}

	private async void OnRefreshClicked(object? sender, EventArgs e)
	{
		if (sender is not VisualElement view) return;

		view.CancelAnimations();
		view.Rotation = 0;
		await view.RotateToAsync(360, 420, Easing.CubicInOut);
		view.Rotation = 0;
	}
}
