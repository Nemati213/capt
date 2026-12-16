namespace Capt.Audio.Transcription;

public sealed record SpeechModels(string VadPath, WhisperModels Whisper)
{
    // A single-file build extracts its assemblies elsewhere. Models stay beside Capt.exe.
    public static SpeechModels LoadPaths(string executableDirectory)
    {
        var root = Path.Combine(executableDirectory, "models");
        var vad = Path.Combine(root, "vad", "silero_vad.onnx");
        var whisper = new WhisperModels(
            Path.Combine(root, "whisper", "ggml-large-v3-turbo-q5_0.bin"),
            Path.Combine(root, "whisper", "ggml-small.bin"));
        if (!File.Exists(vad))
            throw new FileNotFoundException($"Не найдена модель Silero VAD в {root}.", vad);
        if (!File.Exists(whisper.TurboPath) && !File.Exists(whisper.SmallPath))
            throw new FileNotFoundException($"Не найдена модель Whisper в {root}.");
        return new SpeechModels(vad, whisper);
    }
}
