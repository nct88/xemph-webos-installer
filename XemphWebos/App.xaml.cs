namespace XemphWebos;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();
		UserAppTheme = AppTheme.Dark;
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		return new Window(new NavigationPage(new MainPage())
		{
			BarBackgroundColor = Color.FromArgb("#0B0E14"),
			BarTextColor = Colors.White
		});
	}
}
