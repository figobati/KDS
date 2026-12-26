namespace Kds.Infrastructure.Voice;

/// <summary>已装 SAPI 语音（自检 <c>InstalledVoices[]</c>：<c>Name/Culture/Enabled</c>，设计 <c>docs/Design/voice-call.md</c> §3.3）。</summary>
/// <param name="Name">SAPI 语音名（如 <c>Microsoft Huihui Desktop</c>）。</param>
/// <param name="Culture">语音文化名（如 <c>zh-CN</c>）。</param>
/// <param name="Enabled">该语音是否在 Windows 中启用。</param>
public sealed record VoiceInstalledVoice(string Name, string Culture, bool Enabled);
