using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Shapes;

using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Foundation.Collections;
using System.Diagnostics;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace ScaleView.App
{
	/// <summary>
	/// Provides application-specific behavior to supplement the default Application class.
	/// </summary>
	public partial class App : Application
	{
		private static readonly object UnhandledExceptionLogLock = new();
		private Window? _window;
		internal Window? MainWindow => _window;

		/// <summary>
		/// Initializes the singleton application object.  This is the first line of authored code
		/// executed, and as such is the logical equivalent of main() or WinMain().
		/// </summary>
		public App()
		{
			InitializeComponent();
			UnhandledException += OnUnhandledException;
			AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
		}

		private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs args)
		{
			LogUnhandledException("Microsoft.UI.Xaml.Application.UnhandledException", args.Exception);
		}

		private static void OnDomainUnhandledException(object sender, System.UnhandledExceptionEventArgs args)
		{
			var exception = args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString() ?? "Unknown unhandled exception.");
			LogUnhandledException($"AppDomain.UnhandledException (IsTerminating={args.IsTerminating})", exception);
		}

		private static void LogUnhandledException(string source, Exception exception)
		{
			var details = $"{DateTimeOffset.Now:O} [{source}]\r\n{exception}{Environment.NewLine}";
			Debug.WriteLine(details);
			try
			{
				var logDirectory = System.IO.Path.Combine(
					Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
					"Holmesoft",
					"ScaleView");
				Directory.CreateDirectory(logDirectory);
				lock (UnhandledExceptionLogLock)
				{
					File.AppendAllText(System.IO.Path.Combine(logDirectory, "unhandled-exceptions.log"), details);
				}
			}
			catch (Exception loggingException)
			{
				Debug.WriteLine($"Could not write the unhandled-exception log: {loggingException}");
			}
		}

		/// <summary>
		/// Invoked when the application is launched.
		/// </summary>
		/// <param name="args">Details about the launch request and process.</param>
		protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
		{
			_window = new MainWindow();
			_window.Activate();
		}
	}
}
