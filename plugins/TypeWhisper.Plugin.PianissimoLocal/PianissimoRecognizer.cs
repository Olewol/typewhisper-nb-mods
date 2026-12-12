using System.Globalization;
using System.Text;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace TypeWhisper.Plugin.PianissimoLocal;

/// <summary>
/// Runs KlangAI's Pianissimo-no ONNX models (INT8) through ONNX Runtime:
/// nemo128 preprocessor, FastConformer encoder, optional Nynorsk prompt, TDT decoder+joint.
/// The graph inputs/outputs and the greedy TDT loop follow Klang's own pianissimo_onnx.py loader
/// (built on onnx-asr's NeMo transducer decoding), so results match the Python reference.
/// </summary>
internal sealed class PianissimoRecognizer : IDisposable
{
    internal const int SampleRate = 16000;
    private const int EncoderDim = 1024;
    private const int MaxTokensPerStep = 10;
    private const int PromptIndexNn = 104;

    private readonly InferenceSession _preprocessor;
    private readonly InferenceSession _encoder;
    private readonly InferenceSession? _prompt;
    private readonly InferenceSession _decoderJoint;
    private readonly string[] _vocab;
    private readonly int _blankId;
    private readonly int _state1Rows;
    private readonly int _state1Cols;
    private readonly int _state1Depth;
    private readonly int _state2Rows;
    private readonly int _state2Cols;
    private readonly int _state2Depth;
    private bool _disposed;

    internal PianissimoRecognizer(string modelDirectory)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount),
            InterOpNumThreads = 1,
        };
        _preprocessor = new InferenceSession(Path.Combine(modelDirectory, "nemo128.onnx"), options);
        _encoder = new InferenceSession(Path.Combine(modelDirectory, "encoder-model.int8.onnx"), options);
        _prompt = new InferenceSession(Path.Combine(modelDirectory, "prompt.onnx"), options);
        _decoderJoint = new InferenceSession(Path.Combine(modelDirectory, "decoder_joint-model.int8.onnx"), options);

        _vocab = LoadVocab(Path.Combine(modelDirectory, "vocab.txt"), out _blankId);

        (_state1Rows, _state1Cols, _state1Depth) = ShapeOf(_decoderJoint, "input_states_1");
        (_state2Rows, _state2Cols, _state2Depth) = ShapeOf(_decoderJoint, "input_states_2");
    }

    /// <summary>Transcribes mono 16 kHz float samples. Language is "nb" (Bokmål, encoder default) or "nn" (Nynorsk, via prompt.onnx).</summary>
    internal string Decode(ReadOnlySpan<float> samples, string language)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (features, featuresLength) = Preprocess(samples);
        var (encoderOut, encoderLength, encoderStates) = Encode(features, featuresLength);
        if (language == "nn")
        {
            (encoderOut, encoderLength) = ApplyNynorskPrompt(encoderStates, encoderLength);
        }

        var frames = encoderOut.Length / EncoderDim;
        var length = Math.Min(encoderLength, frames);
        if (length <= 0)
        {
            return "";
        }

        var tokens = DecodeTdt(encoderOut, length);
        return Detokenize(tokens);
    }

    private static (int, int, int) ShapeOf(InferenceSession session, string inputName)
    {
        var shape = session.InputMetadata[inputName].Dimensions;
        return (shape[0], shape[1] < 0 ? 1 : shape[1], shape[2]);
    }

    private (float[] Features, long Length) Preprocess(ReadOnlySpan<float> samples)
    {
        var waveforms = new DenseTensor<float>(new[] { 1, samples.Length });
        samples.CopyTo(waveforms.Buffer.Span);
        var lengths = new DenseTensor<long>(new long[] { samples.Length }, new[] { 1 });
        using var results = _preprocessor.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor("waveforms", waveforms),
            NamedOnnxValue.CreateFromTensor("waveforms_lens", lengths),
        });
        var features = results[0].AsTensor<float>().ToArray();
        return (features, results[1].AsTensor<long>()[0]);
    }

    private (float[] Outputs, int Length, float[] States) Encode(float[] features, long featuresLength)
    {
        // The preprocessor output is [1, 128, T]; the encoder length input echoes its length.
        var frames = features.Length / 128;
        var audioSignal = new DenseTensor<float>(features, new[] { 1, 128, frames });
        var length = new DenseTensor<long>(new long[] { featuresLength }, new[] { 1 });
        using var results = _encoder.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor("audio_signal", audioSignal),
            NamedOnnxValue.CreateFromTensor("length", length),
        });
        var outputs = ByName(results, "outputs").AsTensor<float>().ToArray();
        var states = ByName(results, "encoder_states").AsTensor<float>().ToArray();
        var encodedLength = checked((int)ByName(results, "encoded_lengths").AsTensor<long>()[0]);
        return (outputs, encodedLength, states);
    }

    private (float[] Outputs, int Length) ApplyNynorskPrompt(float[] encoderStates, int encodedLength)
    {
        var frames = encoderStates.Length / EncoderDim;
        var states = new DenseTensor<float>(encoderStates, new[] { 1, EncoderDim, frames });
        var promptIndex = new DenseTensor<long>(new long[] { PromptIndexNn }, Array.Empty<int>());
        using var results = _prompt!.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor("encoder_states", states),
            NamedOnnxValue.CreateFromTensor("prompt_index", promptIndex),
        });
        return (results[0].AsTensor<float>().ToArray(), encodedLength);
    }

    private sealed record StepResult(int Token, int Duration, float[] State1, float[] State2);

    // One decoder+joint step at one encoder frame, mirroring onnx-asr's NemoConformerTdt._decode:
    // targets carry the last emitted token (blank before the first), the returned LSTM state is only
    // adopted by the caller when a non-blank token is emitted.
    private StepResult DecodeStep(ReadOnlySpan<float> encoderFrame, int previousToken, float[] state1, float[] state2)
    {
        var encoderOutputs = new DenseTensor<float>(new[] { 1, EncoderDim, 1 });
        encoderFrame.CopyTo(encoderOutputs.Buffer.Span);
        var targets = new DenseTensor<int>(new[] { previousToken }, new[] { 1, 1 });
        var targetLength = new DenseTensor<int>(new[] { 1 }, new[] { 1 });
        var input1 = new DenseTensor<float>(state1, new[] { _state1Rows, _state1Cols, _state1Depth });
        var input2 = new DenseTensor<float>(state2, new[] { _state2Rows, _state2Cols, _state2Depth });
        using var results = _decoderJoint.Run(new[]
        {
            NamedOnnxValue.CreateFromTensor("encoder_outputs", encoderOutputs),
            NamedOnnxValue.CreateFromTensor("targets", targets),
            NamedOnnxValue.CreateFromTensor("target_length", targetLength),
            NamedOnnxValue.CreateFromTensor("input_states_1", input1),
            NamedOnnxValue.CreateFromTensor("input_states_2", input2),
        });
        var logits = ByName(results, "outputs").AsTensor<float>().ToArray();
        var token = ArgMax(logits.AsSpan()[.._vocab.Length]);
        var duration = ArgMax(logits.AsSpan()[_vocab.Length..]);
        return new StepResult(token, duration,
            ByName(results, "output_states_1").AsTensor<float>().ToArray(),
            ByName(results, "output_states_2").AsTensor<float>().ToArray());
    }

    private List<int> DecodeTdt(float[] encoderOut, int encoderLength)
    {
        var state1 = new float[_state1Rows * _state1Cols * _state1Depth];
        var state2 = new float[_state2Rows * _state2Cols * _state2Depth];
        var tokens = new List<int>();
        var previousToken = _blankId;
        var frame = new float[EncoderDim];
        var t = 0;
        var emitted = 0;
        while (t < encoderLength)
        {
            for (var d = 0; d < EncoderDim; d++)
            {
                frame[d] = encoderOut[d * (encoderOut.Length / EncoderDim) + t];
            }

            var step = DecodeStep(frame, previousToken, state1, state2);
            if (step.Token != _blankId)
            {
                state1 = step.State1;
                state2 = step.State2;
                tokens.Add(step.Token);
                previousToken = step.Token;
                emitted++;
            }

            if (step.Duration > 0)
            {
                t += step.Duration;
                emitted = 0;
            }
            else if (step.Token == _blankId || emitted == MaxTokensPerStep)
            {
                t += 1;
                emitted = 0;
            }
        }

        return tokens;
    }

    private string Detokenize(IReadOnlyList<int> tokens)
    {
        var text = new StringBuilder();
        foreach (var token in tokens)
        {
            text.Append(_vocab[token].Replace("▁", " "));
        }

        return text.ToString().TrimStart(' ');
    }

    private static DisposableNamedOnnxValue ByName(
        IEnumerable<DisposableNamedOnnxValue> results, string name) =>
        results.First(value => value.Name == name);

    private static int ArgMax(ReadOnlySpan<float> values)
    {
        var best = 0;
        var bestValue = values[0];
        for (var i = 1; i < values.Length; i++)
        {
            if (values[i] > bestValue)
            {
                best = i;
                bestValue = values[i];
            }
        }

        return best;
    }

    private static string[] LoadVocab(string path, out int blankId)
    {
        var lines = File.ReadAllLines(path);
        var vocab = new string[lines.Length];
        blankId = -1;
        foreach (var line in lines)
        {
            var split = line.LastIndexOf(' ');
            if (split <= 0)
            {
                continue;
            }

            var token = line[..split];
            var id = int.Parse(line[(split + 1)..], CultureInfo.InvariantCulture);
            if (id < vocab.Length)
            {
                vocab[id] = token;
            }

            if (token == "<blk>")
            {
                blankId = id;
            }
        }

        if (blankId < 0)
        {
            throw new InvalidDataException("Vocabulary has no blank token (<blk>).");
        }

        for (var i = 0; i < vocab.Length; i++)
        {
            vocab[i] ??= "<unk>";
        }

        return vocab;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _preprocessor.Dispose();
        _encoder.Dispose();
        _prompt?.Dispose();
        _decoderJoint.Dispose();
    }
}
