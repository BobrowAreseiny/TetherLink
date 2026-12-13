using System.ComponentModel;
using ProxyBridge.Windows.ViewModels;

namespace ProxyBridge.Windows;

public partial class MainPage : ContentPage
{
	private readonly ProxyViewModel _viewModel = new();
	private bool _introPlayed;
	private string _lastEndpoint;

	public MainPage()
	{
		InitializeComponent();
		BindingContext = _viewModel;
		_lastEndpoint = _viewModel.Endpoint;
		_viewModel.PropertyChanged += OnViewModelPropertyChanged;
	}

	protected override void OnAppearing()
	{
		base.OnAppearing();
		_viewModel.Refresh();
		PlayIntro();
	}

	/// <summary>
	/// Микроанимации интерфейса: подсказка под кольцом мягко проявляется,
	/// чип адреса подпрыгивает, когда адрес действительно меняется.
	/// </summary>
	private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		switch (e.PropertyName)
		{
			case nameof(ProxyViewModel.DetailText):
				AnimateDetail();
				break;

			case nameof(ProxyViewModel.Endpoint):
				var endpoint = _viewModel.Endpoint;
				if (string.Equals(endpoint, _lastEndpoint, StringComparison.Ordinal)) return;
				_lastEndpoint = endpoint;
				AnimateChip(EndpointChip);
				break;
		}
	}

	/// <summary>
	/// Появление окна: шапка, кольцо и карточки выезжают по очереди.
	/// Повторно не проигрываем при возврате из фона.
	/// </summary>
	private async void PlayIntro()
	{
		if (_introPlayed) return;
		_introPlayed = true;

		HeaderBar.Opacity = 0;
		HeaderBar.TranslationY = -10;
		PowerRing.Opacity = 0;
		PowerRing.Scale = 0.94;
		PrepareCard(SettingsCard, 12);
		PrepareCard(PhoneCard, 16);
		PrepareCard(LogCard, 20);

		await Task.Delay(30);

		await Task.WhenAll(
			HeaderBar.FadeToAsync(1, 260, Easing.CubicOut),
			HeaderBar.TranslateToAsync(0, 0, 260, Easing.CubicOut));

		await Task.WhenAll(
			PowerRing.FadeToAsync(1, 340, Easing.CubicOut),
			PowerRing.ScaleToAsync(1, 420, Easing.SpringOut));

		await Task.WhenAll(
			RevealCard(SettingsCard, 0),
			RevealCard(PhoneCard, 80),
			RevealCard(LogCard, 160));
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
