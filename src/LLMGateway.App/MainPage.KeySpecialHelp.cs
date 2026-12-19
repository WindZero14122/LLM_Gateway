using Microsoft.UI.Xaml;
using Windows.ApplicationModel.DataTransfer;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private void CopyKeySpecialMediaExamples_Click(object sender, RoutedEventArgs e)
        => CopyKeyProtocolExamples(KeySpecialModelHelp.NativeMediaRequests(KeyApiEndpointText.Text));

    private void CopyKeyTextExamples_Click(object sender, RoutedEventArgs e)
        => CopyKeyProtocolExamples(KeySpecialModelHelp.TextRequests(KeyApiEndpointText.Text));

    private void CopyKeyBailianExamples_Click(object sender, RoutedEventArgs e)
        => CopyKeyProtocolExamples(KeySpecialModelHelp.BailianWireRequests(KeyApiEndpointText.Text));

    private void CopyKeyProtocolExamples(string example)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(example);
            Clipboard.SetContent(package);
            KeySpecialMediaCopyStatus.Text = "已复制请求示例。请替换占位符后再发送。";
        }
        catch (Exception)
        {
            KeySpecialMediaCopyStatus.Text = "复制失败，请重试。";
        }
    }
}
