using System.Text.Json;

namespace LLMGateway.ComputerUseSmoke;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--locate-cli")
        {
            File.WriteAllText(args[1], JsonSerializer.Serialize(new { cliPath = LLMGateway.App.CodexDesktopPackageLocator.FindCliPath() }));
            return;
        }
        ApplicationConfiguration.Initialize();
        var reportPath = args.Length == 1 ? args[0] : Path.Combine(AppContext.BaseDirectory, "result.json");
        var challenge = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        using var form = new Form
        {
            Text = "Computer Use fixture", ClientSize = new Size(600, 360),
            StartPosition = FormStartPosition.CenterScreen, BackColor = Color.White,
            Font = new Font("Segoe UI", 12), FormBorderStyle = FormBorderStyle.FixedSingle,
            MaximizeBox = false
        };
        form.Controls.Add(new Label { Text = "Enter the visible code and verify", Bounds = new Rectangle(30, 25, 540, 30) });
        form.Controls.Add(new Label { Text = challenge, Bounds = new Rectangle(30, 75, 540, 50), Font = new Font("Consolas", 26) });
        var input = new TextBox { Bounds = new Rectangle(30, 150, 350, 35), AccessibleName = "Verification code" };
        var verify = new Button { Text = "Verify", Bounds = new Rectangle(400, 148, 160, 40) };
        var result = new Label { Text = "Waiting", Bounds = new Rectangle(30, 225, 540, 60) };
        verify.Click += (_, _) =>
        {
            var passed = input.Text == challenge;
            result.Text = passed ? "Verified: desktop input and screenshot loop passed" : "Code mismatch";
            result.ForeColor = passed ? Color.DarkGreen : Color.DarkRed;
            if (passed)
                File.WriteAllText(reportPath, JsonSerializer.Serialize(new { passed, challengeLength = challenge.Length, verifiedAt = DateTimeOffset.UtcNow }));
        };
        form.Controls.AddRange([input, verify, result]);
        Application.Run(form);
    }
}
