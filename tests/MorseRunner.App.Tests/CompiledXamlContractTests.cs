namespace MorseRunner.App.Tests;

public sealed class CompiledXamlContractTests
{
    [Fact]
    public void ApplicationIconIsPackagedAndUsedByEveryWindow()
    {
        string root = FindRepositoryRoot();
        string appRoot = Path.Combine(root, "src", "MorseRunner.App");
        string project = File.ReadAllText(
            Path.Combine(appRoot, "MorseRunner.App.csproj"));

        Assert.Contains(
            "<ApplicationIcon>Assets\\AppIcon.ico</ApplicationIcon>",
            project,
            StringComparison.Ordinal);
        Assert.Contains(
            "<AvaloniaResource Include=\"Assets\\AppIcon.ico\" />",
            project,
            StringComparison.Ordinal);

        foreach (string window in
                 new[] { "MainWindow.axaml", "HelpWindow.axaml", "ScoreWindow.axaml" })
        {
            string xaml = File.ReadAllText(
                Path.Combine(appRoot, "Views", window));
            Assert.Contains(
                "Icon=\"/Assets/AppIcon.ico\"",
                xaml,
                StringComparison.Ordinal);
        }

        Assert.True(
            new FileInfo(Path.Combine(appRoot, "Assets", "AppIcon.ico")).Length > 0);
        Assert.True(
            new FileInfo(Path.Combine(appRoot, "Assets", "AppIcon.png")).Length > 0);
    }

    [Fact]
    public void MainWindowRetainsKeyboardFirstSemanticControls()
    {
        string xaml = File.ReadAllText(
            Path.Combine(
                FindRepositoryRoot(),
                "src",
                "MorseRunner.App",
                "Views",
                "MainWindow.axaml"));

        Assert.Contains(
            "x:DataType=\"viewModels:MainWindowViewModel\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains("x:Name=\"CallEntryBox\"", xaml, StringComparison.Ordinal);
        Assert.Contains("x:Name=\"QsoLog\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Gesture=\"F1\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Gesture=\"F12\"", xaml, StringComparison.Ordinal);
        Assert.Contains(
            "Gesture=\"F11\" Command=\"{Binding WipeCommand}\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains(
            "Gesture=\"Ctrl+U\" Command=\"{Binding ToggleContinuousActivityCommand}\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains(
            "Gesture=\"Alt+F9\" Command=\"{Binding SpeedDownCommand}\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains(
            "Gesture=\"Alt+F10\" Command=\"{Binding SpeedUpCommand}\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains("Score  Ctrl+F11", xaml, StringComparison.Ordinal);
        Assert.Contains("Gesture=\"Shift+F9\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Gesture=\"Ctrl+F9\"", xaml, StringComparison.Ordinal);
        Assert.True(CountOccurrences(xaml, "<KeyBinding") >= 29);
        Assert.Contains(
            "ItemsSource=\"{Binding QsoLog}\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains(
            "ItemsSource=\"{Binding Contests}\"",
            xaml,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ScoreWindowHasCompiledBindingsAndCloseAction()
    {
        string xaml = File.ReadAllText(
            Path.Combine(
                FindRepositoryRoot(),
                "src",
                "MorseRunner.App",
                "Views",
                "ScoreWindow.axaml"));

        Assert.Contains(
            "x:DataType=\"viewModels:ScoreWindowViewModel\"",
            xaml,
            StringComparison.Ordinal);
        Assert.Contains("x:Name=\"CloseButton\"", xaml, StringComparison.Ordinal);
        Assert.Contains("Click=\"CloseClick\"", xaml, StringComparison.Ordinal);
        Assert.Contains("LOCAL SCORE TABLE", xaml, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.Name=\"Local score table\"", xaml, StringComparison.Ordinal);
        Assert.Contains("HorizontalContentAlignment\" Value=\"Stretch\"", xaml, StringComparison.Ordinal);
    }

    private static int CountOccurrences(string value, string token)
    {
        int count = 0;
        int index = 0;
        while ((index = value.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += token.Length;
        }

        return count;
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "MorseRunnerXPlat.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }
}
