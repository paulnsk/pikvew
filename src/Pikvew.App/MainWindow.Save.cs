using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using Pikvew.App.Imaging;

namespace Pikvew.App;

public partial class MainWindow
{
    private void UpdateSaveButton() => SaveRotationButton.Visibility =
        ImageCanvas.QuarterTurns != 0 && _model.Playback.Document is { IsAnimated: false, CanSaveRotation: true } ? Visibility.Visible : Visibility.Collapsed;

    private async void OnSaveRotation(object sender, RoutedEventArgs e) => await RunAsync(SaveRotationAsync);

    private async Task SaveRotationAsync()
    {
        if (_fileOperation || !_model.IsViewing || SaveRotationButton.Visibility != Visibility.Visible) return;
        var path = _model.CurrentPath;
        var turns = ImageCanvas.QuarterTurns;
        var document = _model.Playback.Document;
        _fileOperation = true;
        RestoreCursor();
        try
        {
            var stamp = _model.Browser.Files.FirstOrDefault(file => file.Path == path);
            var bytes = await Task.Run(() =>
            {
                var file = new FileInfo(path);
                if (stamp != null && (stamp.Length != file.Length || stamp.Modified != file.LastWriteTimeUtc))
                    throw new IOException("The original file has changed. Open it again before saving.");
                return File.ReadAllBytes(path);
            });
            var edit = await Task.Run(() => new RotationEdit(bytes, turns));
            bool StillCurrent() => _model.IsViewing && _model.Playback.Document == document && ImageCanvas.QuarterTurns == turns;
            if (!StillCurrent()) return;
            var destination = ChooseSaveTarget(path, edit);
            if (destination is null || !StillCurrent()) return;
            var overwrite = string.Equals(destination, path, StringComparison.OrdinalIgnoreCase);
            SaveRotationButton.IsEnabled = false;
            Cursor = Cursors.Wait;
            await Task.Run(() => ImageSave.Write(destination, edit, overwrite ? bytes : null));
            if (!StillCurrent()) return;
            if (!overwrite) RecordFolderVisit(Path.GetDirectoryName(destination)!);
            _browserSelection = [destination];
            _metadataPath = "";
            await _model.OpenSavedAsync(destination);
        }
        finally
        {
            Cursor = null;
            SaveRotationButton.IsEnabled = true;
            _fileOperation = false;
        }
    }

    private string? ChooseSaveTarget(string path, RotationEdit edit)
    {
        var panel = new StackPanel { Margin = new Thickness(22) };
        var dialog = new Window
        {
            Owner = this, Title = "Save rotated image", Width = 480, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Background, Foreground = Foreground, ShowInTaskbar = false, Content = panel
        };
        panel.Children.Add(new TextBlock { Text = Path.GetFileName(path), FontWeight = FontWeights.SemiBold,
            FontSize = 16, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = path });
        if (edit.SeparateCopyOnly)
            panel.Children.Add(new TextBlock { Text = "This JPEG contains multiple images. Save the rotated main photo as a separate JPEG. The original keeps all additional images.",
                Margin = new Thickness(0, 10, 0, 4), TextWrapping = TextWrapping.Wrap });
        if (edit.NeedsChoice)
        {
            panel.Children.Add(new TextBlock { Text = "A lossless JPEG rotation would cut off edge pixels.",
                Margin = new Thickness(0, 10, 0, 4), TextWrapping = TextWrapping.Wrap });
            RadioButton Option(string label, SaveMode mode)
            {
                var radio = new RadioButton { Content = label, Foreground = Foreground, Margin = new Thickness(0, 12, 0, 0) };
                radio.Checked += (_, _) => edit.Mode = mode;
                panel.Children.Add(radio);
                return radio;
            }
            var encode = Option("Re-encode JPEG · keep all pixels, some quality loss", SaveMode.Reencode);
            encode.IsChecked = true;
            var row = new DockPanel { Margin = new Thickness(18, 8, 0, 0) };
            var quality = new TextBlock { Text = "Quality 100", Width = 86 };
            var slider = new Slider { Minimum = 1, Maximum = 100, Value = 100, IsSnapToTickEnabled = true, TickFrequency = 1 };
            slider.ValueChanged += (_, _) => { edit.Quality = (int)slider.Value; quality.Text = $"Quality {edit.Quality}"; };
            encode.Checked += (_, _) => row.IsEnabled = true;
            encode.Unchecked += (_, _) => row.IsEnabled = false;
            row.Children.Add(quality);
            row.Children.Add(slider);
            panel.Children.Add(row);
            var edges = new List<string>();
            if (edit.TrimRight > 0) edges.Add($"{edit.TrimRight} px from right");
            if (edit.TrimBottom > 0) edges.Add($"{edit.TrimBottom} px from bottom");
            Option($"Lossless crop · {string.Join(", ", edges)} (source)", SaveMode.Trim).IsEnabled = edit.CanTrim;
            Option("EXIF only · some apps may ignore the rotation", SaveMode.Orientation);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 24, 0, 0) };
        panel.Children.Add(buttons);
        var overwrite = new Button { Content = "Overwrite", IsDefault = true, ToolTip = "Overwrite (Enter)" };
        var saveAs = new Button { Content = "Save as…", Margin = new Thickness(8, 0, 8, 0) };
        if (edit.SeparateCopyOnly) saveAs.IsDefault = true;
        else buttons.Children.Add(overwrite);
        buttons.Children.Add(saveAs);
        buttons.Children.Add(new Button { Content = "Cancel", IsCancel = true, ToolTip = "Cancel (Esc)" });
        string? destination = null;
        overwrite.Click += (_, _) => { destination = path; dialog.DialogResult = true; };
        saveAs.Click += (_, _) =>
        {
            var ext = Path.GetExtension(path);
            var picker = new SaveFileDialog { InitialDirectory = Path.GetDirectoryName(path), DefaultExt = ext,
                Filter = $"Image (*{ext})|*{ext}", FileName = Path.GetFileNameWithoutExtension(path) + "_rotated" + ext };
            picker.FileOk += (_, args) =>
            {
                if (edit.SeparateCopyOnly && string.Equals(picker.FileName, path, StringComparison.OrdinalIgnoreCase))
                {
                    args.Cancel = true;
                    MessageBox.Show(dialog, "Choose a different file to keep all original images.", dialog.Title);
                    return;
                }
                if (string.Equals(Path.GetExtension(picker.FileName), ext, StringComparison.OrdinalIgnoreCase)) return;
                args.Cancel = true;
                MessageBox.Show(dialog, $"Use the original {ext} extension.", dialog.Title);
            };
            if (picker.ShowDialog(dialog) != true) return;
            destination = picker.FileName;
            dialog.DialogResult = true;
        };
        dialog.Loaded += (_, _) => (edit.SeparateCopyOnly ? saveAs : overwrite).Focus();
        return dialog.ShowDialog() == true ? destination : null;
    }
}
