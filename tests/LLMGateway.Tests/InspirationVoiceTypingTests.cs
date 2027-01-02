using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Server.Media;

namespace LLMGateway.Tests;

public sealed class InspirationVoiceTypingTests
{
    [Fact]
    public void BuildWaveBytesCreatesValid16KhzMonoPcmWaveAcceptedByBailianWaveInput()
    {
        var pcm = new byte[WindowsAudioRecorder.BytesPerSecond]; // 1 second of 16kHz 16-bit mono PCM
        var wave = WindowsAudioRecorder.BuildWaveBytes(pcm);

        Assert.Equal(44 + pcm.Length, wave.Length);
        Assert.Equal(1000, BailianWaveInput.ReadDurationMilliseconds(wave));
    }

    [Fact]
    public void BuildWaveBytesAlignsOddPcmByteLengthTo16BitSampleBoundary()
    {
        var pcm = new byte[3201];
        var wave = WindowsAudioRecorder.BuildWaveBytes(pcm);

        Assert.Equal(44 + 3200, wave.Length);
        Assert.Equal(100, BailianWaveInput.ReadDurationMilliseconds(wave));
    }

    [Fact]
    public void TryExtractTranscriptTextParsesOpenAiJsonAndPlainText()
    {
        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.OpenAiTranscriptions,
            "application/json",
            """{"text":"  你好，世界  "}""",
            out var jsonText));
        Assert.Equal("你好，世界", jsonText);

        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.OpenAiTranscriptions,
            "text/plain",
            "  hello world \n",
            out var plainText));
        Assert.Equal("hello world", plainText);
    }

    [Fact]
    public void TryExtractTranscriptTextParsesBailianMultimodalAndLegacyOutput()
    {
        var multimodal = """
        {
          "output": {
            "choices": [
              {
                "finish_reason": "stop",
                "message": {
                  "role": "assistant",
                  "content": [
                    { "text": "第一句，" },
                    { "text": "第二句。" }
                  ]
                }
              }
            ]
          }
        }
        """;
        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.BailianTranscriptions,
            "application/json",
            multimodal,
            out var text));
        Assert.Equal("第一句，第二句。", text);

        var legacy = """{"output":{"text":" 兼容文本输出 "}}""";
        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.BailianTranscriptions,
            "application/json",
            legacy,
            out var legacyText));
        Assert.Equal("兼容文本输出", legacyText);
    }

    [Fact]
    public void TryExtractTranscriptTextParsesMiMoResponse()
    {
        var mimo = """
        {
          "choices": [
            {
              "finish_reason": "stop",
              "message": {
                "role": "assistant",
                "content": "  小米语音识别结果  "
              }
            }
          ]
        }
        """;
        Assert.True(InternalVoiceTranscriptionService.TryExtractTranscriptText(
            UpstreamProtocol.MiMoTranscriptions,
            "application/json",
            mimo,
            out var text));
        Assert.Equal("小米语音识别结果", text);
    }
}
