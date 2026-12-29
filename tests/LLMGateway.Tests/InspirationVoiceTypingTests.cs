using LLMGateway.App;
using System.Runtime.InteropServices;

namespace LLMGateway.Tests;

public sealed class InspirationVoiceTypingTests
{
    [Fact]
    public void Rejects_background_window_and_conflicting_keys()
    {
        foreach (var key in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C, 0x48 })
            Assert.False(WindowsVoiceTyping.TryInvoke(1, () => 1, k => k == key, _ => throw new InvalidOperationException()));
        foreach (var owner in new[] { 0, 2 })
            Assert.False(WindowsVoiceTyping.TryInvoke(owner, () => 1, _ => false, _ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 1)]
    [InlineData(4, 0)]
    public void Sends_one_chord_and_releases_only_outstanding_keys(int sent, int releases)
    {
        var calls = new List<WindowsVoiceTyping.Input[]>();
        var result = WindowsVoiceTyping.TryInvoke(1, () => 1, _ => false, inputs =>
        {
            calls.Add(inputs);
            return (uint)sent;
        });
        Assert.Equal(sent == 4, result);
        Assert.Equal(40, Marshal.SizeOf<WindowsVoiceTyping.Input>());
        Assert.Equal(releases == 0 ? 1 : 2, calls.Count);
        Assert.All(calls[0], input => Assert.Equal(1u, input.Type));
        Assert.Equal(new ushort[] { 0x5B, 0x48, 0x48, 0x5B }, calls[0].Select(i => i.Key));
        Assert.Equal(new uint[] { 1, 0, 2, 3 }, calls[0].Select(i => i.Flags));
        if (releases > 0)
            Assert.Equal(calls[0][^releases..], calls[1]);
    }
}
