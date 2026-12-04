using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using System.Windows.Input;

namespace CapturePrototype;

public partial class ReviewWindow : Window
{
    internal ReviewWindow(CaptureResult result)
    {
        InitializeComponent();
        CaptureStatus.Text = result.Status;
        CapturedText.Text = result.Text ?? "";
        SourceApp.Text = result.Source.AppName;
        SourceTitle.Text = result.Source.Title;
        SourceLink.Text = result.Url?.Address ?? "";
        SourceLinkStatus.Text = result.Url?.Origin ?? "No source link was reported. You can paste one here.";
        Loaded += (_, _) =>
        {
            FitWorkArea();
            if (result.Text is null)
                Keyboard.Focus(CapturedText);
            else
                Keyboard.Focus(DoneButton);
        };
        DpiChanged += (_, _) => FitWorkArea();
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape)
                return;

            args.Handled = true;
            Close();
        };
    }

    private void FitWorkArea()
    {
        var screen = Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        MaxHeight = Math.Max(MinHeight, screen.WorkingArea.Height / dpi.DpiScaleY - 24);
        MaxWidth = Math.Max(MinWidth, screen.WorkingArea.Width / dpi.DpiScaleX - 24);
    }

    private void CloseReview(object sender, RoutedEventArgs e) => Close();
}
