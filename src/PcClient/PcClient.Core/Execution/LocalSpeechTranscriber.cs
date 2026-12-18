using System.Diagnostics;
using System.Text;
using Arc.Protocol;

namespace PcClient.Core.Execution;

/// <summary>
/// Runs an optional local speech-to-text CLI on the PC (such as whisper-cli / whisper.cpp / faster-whisper / SenseVoice)
/// to deliver high-accuracy bilingual coding dictation without cloud STT costs or cloud server CPU load.
/// </summary>
internal sealed class LocalSpeechTranscriber(Action<string, string, string> log)
{
    private static readonly TimeSpan TranscriptionTimeout = TimeSpan.FromSeconds(45);

    public async Task<SpeechTranscribeResult> TranscribeAsync(
        byte[] audioBytes,
        string contentType,
        string language,
        string? configuredCommand,
        CancellationToken cancellationToken)
    {
        if (audioBytes.Length == 0)
        {
            return new SpeechTranscribeResult("failed", Error: "未收到有效音频内容。");
        }

        string? commandTemplate = ResolveCommandTemplate(configuredCommand);
        var offline = string.IsNullOrWhiteSpace(commandTemplate) ? FindOfflineWhisper() : null;
        if (string.IsNullOrWhiteSpace(commandTemplate) && offline is null)
        {
            return new SpeechTranscribeResult(
                "failed",
                Error: "电脑端未配置本地语音识别工具（如 whisper-cli / whisper / SenseVoice）。可在 PC 客户端「高级 → 连接与工具配置」中填入本地 STT 命令，或在手机端切回「本机识别」。");
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "arc-stt");
        Directory.CreateDirectory(tempRoot);
        string ext = ResolveAudioExtension(contentType);
        string rawPath = Path.Combine(tempRoot, $"arc-voice-{Guid.NewGuid():N}{ext}");
        string? wavPath = null;

        try
        {
            await File.WriteAllBytesAsync(rawPath, audioBytes, cancellationToken).ConfigureAwait(false);
            string inputPath = rawPath;

            // whisper.cpp / whisper-cli natively expects 16kHz mono WAV; convert if ffmpeg is available.
            if (!ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) && commandTemplate is not null && NeedsWavConversion(commandTemplate))
            {
                string candidateWav = Path.Combine(tempRoot, $"arc-voice-{Guid.NewGuid():N}.wav");
                if (await TryConvertToWav16kAsync(rawPath, candidateWav, cancellationToken).ConfigureAwait(false))
                {
                    wavPath = candidateWav;
                    inputPath = candidateWav;
                }
            }

            (string fileName, List<string> args) = offline is { } local
                ? (local.Python, ["-I", "-X", "utf8", "-c", WhisperScript, local.Model, inputPath, language])
                : BuildInvocation(commandTemplate!, inputPath, language);
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = Process.Start(psi);
            if (process is null)
            {
                return new SpeechTranscribeResult("failed", Error: $"无法启动电脑端语音识别程序：{fileName}");
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TranscriptionTimeout);

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await WaitForToolAsync(process, timeoutCts.Token).ConfigureAwait(false);

            string stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
            string stderr = (await stderrTask.ConfigureAwait(false)).Trim();

            if (process.ExitCode != 0)
            {
                log("WARN", "Speech", $"Local STT exited with code {process.ExitCode}: {Clip(stderr, 200)}");
                return new SpeechTranscribeResult(
                    "failed",
                    Error: $"电脑端语音识别执行失败 (exit {process.ExitCode})：{Clip(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr, 240)}");
            }

            string text = NormalizeTranscript(stdout);
            if (string.IsNullOrWhiteSpace(text))
            {
                // Some whisper CLIs write <input>.txt beside the audio file.
                string txtSidecar = inputPath + ".txt";
                string txtAltSidecar = Path.ChangeExtension(inputPath, ".txt");
                string? sidecar = File.Exists(txtSidecar) ? txtSidecar : (File.Exists(txtAltSidecar) ? txtAltSidecar : null);
                if (sidecar is not null)
                {
                    text = NormalizeTranscript(await File.ReadAllTextAsync(sidecar, Encoding.UTF8, cancellationToken).ConfigureAwait(false));
                    try { File.Delete(sidecar); } catch { }
                }
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                return new SpeechTranscribeResult("failed", Error: "未识别到清晰语音内容，请靠近麦克风重试。");
            }

            return new SpeechTranscribeResult("ready", Text: Clip(text, 16_000));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new SpeechTranscribeResult("failed", Error: "电脑端语音识别超时，请缩短语音长度或换用更轻量的本地模型。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log("WARN", "Speech", $"Local STT execution error: {ex.Message}");
            return new SpeechTranscribeResult("failed", Error: $"电脑端语音识别启动失败：{Clip(ex.Message, 240)}");
        }
        finally
        {
            TryDelete(rawPath);
            TryDelete(rawPath + ".txt");
            TryDelete(Path.ChangeExtension(rawPath, ".txt"));
            if (wavPath is not null) TryDelete(wavPath);
        }
    }

    private const string WhisperScript = """
        import sys
        from faster_whisper import WhisperModel
        model, audio, language = sys.argv[1:]
        engine = WhisperModel(model, device="cpu", compute_type="int8", local_files_only=True)
        segments, _ = engine.transcribe(audio, language=None if language == "auto" else language.split("-")[0],
                                        beam_size=3, vad_filter=True)
        print("".join(segment.text for segment in segments))
        """;

    private static (string Python, string Model)? FindOfflineWhisper()
    {
        string? python = LocalTools.FindExecutable(OperatingSystem.IsWindows() ? "python.exe" : "python3");
        if (python is null) return null;
        string cache = Environment.GetEnvironmentVariable("HF_HUB_CACHE") ??
            Path.Combine(Environment.GetEnvironmentVariable("HF_HOME") ??
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "huggingface"), "hub");
        foreach (string size in new[] { "small", "base", "tiny", "medium" })
        {
            string snapshots = Path.Combine(cache, $"models--Systran--faster-whisper-{size}", "snapshots");
            if (!Directory.Exists(snapshots)) continue;
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(snapshots))
                {
                    if (File.Exists(Path.Combine(dir, "model.bin")) && File.Exists(Path.Combine(dir, "tokenizer.json")) &&
                        File.Exists(Path.Combine(dir, "config.json"))) return (python, dir);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    private static string? ResolveCommandTemplate(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        string? envCmd = Environment.GetEnvironmentVariable("ARC_SPEECH_CMD");
        if (!string.IsNullOrWhiteSpace(envCmd)) return envCmd.Trim();

        // Probe common local STT binaries on PATH.
        string[] candidates = OperatingSystem.IsWindows()
            ? ["whisper-cli.exe", "whisper.exe", "faster-whisper-xxl.exe", "sensevoice-cli.exe"]
            : ["whisper-cli", "whisper", "faster-whisper", "sensevoice-cli"];
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;

        foreach (string candidate in candidates)
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string full = Path.Combine(dir.Trim(), candidate);
                if (File.Exists(full)) return $"\"{full}\"";
            }
        }
        return null;
    }

    private static (string FileName, List<string> Args) BuildInvocation(string template, string inputPath, string language)
    {
        List<string> tokens = SplitCommandLine(template);
        if (tokens.Count == 0) throw new InvalidOperationException("Empty speech CLI command.");

        string exe = tokens[0];
        bool hasInputPlaceholder = false;
        string normalizedLang = string.IsNullOrWhiteSpace(language) ? "auto" : language.Trim();
        var args = new List<string>();

        for (int i = 1; i < tokens.Count; i++)
        {
            string token = tokens[i];
            if (token.Contains("{input}", StringComparison.OrdinalIgnoreCase))
            {
                hasInputPlaceholder = true;
                token = token.Replace("{input}", inputPath, StringComparison.OrdinalIgnoreCase);
            }
            if (token.Contains("{language}", StringComparison.OrdinalIgnoreCase))
            {
                token = token.Replace("{language}", normalizedLang, StringComparison.OrdinalIgnoreCase);
            }
            args.Add(token);
        }

        if (!hasInputPlaceholder)
        {
            string exeName = Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();
            if (exeName.Contains("whisper-cli", StringComparison.Ordinal))
            {
                args.Add("--no-timestamps");
                if (!string.Equals(normalizedLang, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("-l");
                    args.Add(normalizedLang);
                }
                args.Add("-f");
                args.Add(inputPath);
            }
            else if (exeName == "whisper")
            {
                args.Add(inputPath);
                args.Add("--output_format");
                args.Add("txt");
                args.Add("--output_dir");
                args.Add(Path.GetDirectoryName(inputPath) ?? Path.GetTempPath());
                if (!string.Equals(normalizedLang, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("--language");
                    args.Add(normalizedLang);
                }
            }
            else
            {
                args.Add(inputPath);
            }
        }

        return (exe, args);
    }

    private static bool NeedsWavConversion(string commandTemplate)
    {
        string lower = commandTemplate.ToLowerInvariant();
        return lower.Contains("whisper-cli", StringComparison.Ordinal) ||
            lower.Contains("whisper.cpp", StringComparison.Ordinal) ||
            lower.Contains("sensevoice", StringComparison.Ordinal);
    }

    private static async Task<bool> TryConvertToWav16kAsync(string inputPath, string wavPath, CancellationToken cancellationToken)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = LocalTools.Ffmpeg ?? "ffmpeg",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(inputPath);
            psi.ArgumentList.Add("-ar");
            psi.ArgumentList.Add("16000");
            psi.ArgumentList.Add("-ac");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("pcm_s16le");
            psi.ArgumentList.Add(wavPath);

            using var process = Process.Start(psi);
            if (process is null) return false;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await WaitForToolAsync(process, timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0 && File.Exists(wavPath);
        }
        catch
        {
            return false;
        }
    }

    internal static async Task WaitForToolAsync(Process process, CancellationToken token)
    {
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            throw;
        }
    }

    private static List<string> SplitCommandLine(string commandLine)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;
        char quoteChar = '\0';

        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (inQuotes)
            {
                if (c == quoteChar)
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = c;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(c);
            }
        }

        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    private static string ResolveAudioExtension(string contentType) => contentType.ToLowerInvariant() switch
    {
        "audio/wav" or "audio/x-wav" => ".wav",
        "audio/ogg" => ".ogg",
        "audio/webm" => ".webm",
        "audio/mpeg" => ".mp3",
        "audio/aac" => ".aac",
        _ => ".m4a"
    };

    private static string NormalizeTranscript(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith("whisper_", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return string.Join(" ", lines).Trim();
    }

    private static string Clip(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
