using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private string? _displayedKeyProtocolBaseUrl;

    private void KeyProtocolExamples_Loaded(object sender, RoutedEventArgs e)
        => UpdateLocalApiUsageHint();

    private void RefreshKeyProtocolExampleDocuments(string apiBaseUrl)
    {
        if (KeyTextExampleDocument is not { } text || KeySearchExampleDocument is not { } search ||
            KeyMediaExampleDocument is not { } media || KeyBailianExampleDocument is not { } bailian)
        {
            return;
        }

        if (string.Equals(_displayedKeyProtocolBaseUrl, apiBaseUrl, StringComparison.Ordinal) &&
            !string.IsNullOrEmpty(text.Text))
        {
            return;
        }

        text.Text = KeySpecialModelHelp.TextRequests(apiBaseUrl);
        search.Text = KeySpecialModelHelp.SearchAndUsageRequests(apiBaseUrl);
        media.Text = KeySpecialModelHelp.NativeMediaRequests(apiBaseUrl);
        bailian.Text = KeySpecialModelHelp.BailianWireRequests(apiBaseUrl);
        _displayedKeyProtocolBaseUrl = apiBaseUrl;
    }

    private void CopyKeySpecialMediaExamples_Click(object sender, RoutedEventArgs e)
        => CopyKeyProtocolExamples(KeySpecialModelHelp.NativeMediaRequests(KeyApiEndpointText.Text), KeySpecialMediaCopyStatus);

    private void CopyKeyTextExamples_Click(object sender, RoutedEventArgs e)
        => CopyKeyProtocolExamples(KeySpecialModelHelp.TextRequests(KeyApiEndpointText.Text), KeyTextCopyStatus);

    private void CopyKeyBailianExamples_Click(object sender, RoutedEventArgs e)
        => CopyKeyProtocolExamples(KeySpecialModelHelp.BailianWireRequests(KeyApiEndpointText.Text), KeyBailianCopyStatus);

    private static void CopyKeyProtocolExamples(string example, TextBlock status)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(example);
            Clipboard.SetContent(package);
            status.Text = "已复制请求示例。请替换占位符后再发送。";
        }
        catch (Exception)
        {
            status.Text = "复制失败，请重试。";
        }
    }
}
