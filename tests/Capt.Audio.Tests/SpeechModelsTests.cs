using Capt.Audio.Transcription;

namespace Capt.Audio.Tests;

public class SpeechModelsTests
{
    [Fact]
    public void MissingLocalModelsCannotFallBackToAnotherInstallation()
    {
        var root = Directory.CreateTempSubdirectory("capt-models-");
        try
        {
            var vad = root.CreateSubdirectory("models/vad");
            var whisper = root.CreateSubdirectory("models/whisper");
            File.WriteAllBytes(Path.Combine(vad.FullName, "silero_vad.onnx"), []);
            Assert.Throws<FileNotFoundException>(() => SpeechModels.LoadPaths(root.FullName));
            var small = Path.Combine(whisper.FullName, "ggml-small.bin");
            File.WriteAllBytes(small, []);
            Assert.Equal(small, SpeechModels.LoadPaths(root.FullName).Whisper.SmallPath);

            var app = root.CreateSubdirectory("another-app");
            Assert.Throws<FileNotFoundException>(() => SpeechModels.LoadPaths(app.FullName));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
