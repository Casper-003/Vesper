using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Vesper.Core;

namespace Vesper.App.Audio;

internal sealed class OnnxMdxSeparator : IDisposable
{
    private const int IdleReleaseSeconds = 45;

    private readonly SemaphoreSlim sessionGate = new(1, 1);
    private readonly System.Threading.Timer idleTimer;
    private readonly DxgiAdapterChoice gpuChoice;

    private InferenceSession? activeSession;
    private string? activeModelId;
    private string? activeModelPath;
    private string activeInputName = "";
    private string activeOutputName = "";
    private string activeProviderName = "";
    private bool activeUsingDirectMl;
    private int disposedFlag;
    private bool IsDisposed => Volatile.Read(ref disposedFlag) != 0;

    public DxgiAdapterChoice DetectedGpu => gpuChoice;

    public OnnxMdxSeparator()
    {
        gpuChoice = DxgiGpuSelector.DetectPreferredAdapter();
        idleTimer = new System.Threading.Timer(_ => ReleaseIdleSession(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public async Task<(float[] InstrumentalLeft, float[] InstrumentalRight, string ExecutionProvider)> SeparateAsync(
        SeparationModelSpec spec,
        string modelPath,
        float[] left44k1,
        float[] right44k1,
        Action<int, int, string>? onChunkProgress = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        await sessionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            idleTimer.Change(Timeout.Infinite, Timeout.Infinite);

            EnsureSessionLoaded(spec, modelPath, forceCpu: false);
            var stft = new MdxStftProcessor(spec);
            int[] tensorShape = [1, 4, spec.DimF, spec.DimT];

            try
            {
                var result = stft.Process(
                    left44k1,
                    right44k1,
                    inferChunk: (inputFlat, outputFlat) =>
                    {
                        RunChunkInference(inputFlat, outputFlat, tensorShape);
                    },
                    onChunkProgress: (chunk, total) => onChunkProgress?.Invoke(chunk, total, activeProviderName),
                    ct: ct);
                return (result.InstrumentalLeft, result.InstrumentalRight, activeProviderName);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch when (activeUsingDirectMl)
            {
                // If DirectML execution fails mid-run on a driver quirk, gracefully rebuild on CPU and retry.
                EnsureSessionLoaded(spec, modelPath, forceCpu: true);
                var result = stft.Process(
                    left44k1,
                    right44k1,
                    inferChunk: (inputFlat, outputFlat) =>
                    {
                        RunChunkInference(inputFlat, outputFlat, tensorShape);
                    },
                    onChunkProgress: (chunk, total) => onChunkProgress?.Invoke(chunk, total, activeProviderName),
                    ct: ct);
                return (result.InstrumentalLeft, result.InstrumentalRight, activeProviderName);
            }
        }
        finally
        {
            try
            {
                if (IsDisposed)
                    DisposeActiveSessionLocked();
                else if (activeSession is not null)
                    idleTimer.Change(TimeSpan.FromSeconds(IdleReleaseSeconds), Timeout.InfiniteTimeSpan);
            }
            finally
            {
                sessionGate.Release();
            }
        }
    }

    private void RunChunkInference(float[] inputFlat, float[] outputFlat, int[] tensorShape)
    {
        var session = activeSession ?? throw new InvalidOperationException("ONNX 推理会话未初始化。");
        var inputTensor = new DenseTensor<float>(inputFlat.AsMemory(), tensorShape);
        var inputs = new NamedOnnxValue[] { NamedOnnxValue.CreateFromTensor(activeInputName, inputTensor) };

        using var results = session.Run(inputs);
        var outTensor = results.First(r => r.Name == activeOutputName).AsTensor<float>();
        if (outTensor is DenseTensor<float> dense)
        {
            dense.Buffer.Span.CopyTo(outputFlat);
            return;
        }

        int dimF = tensorShape[2];
        int dimT = tensorShape[3];
        int idx = 0;
        for (int c = 0; c < 4; c++)
            for (int f = 0; f < dimF; f++)
                for (int t = 0; t < dimT; t++)
                    outputFlat[idx++] = outTensor[0, c, f, t];
    }

    private void EnsureSessionLoaded(SeparationModelSpec spec, string modelPath, bool forceCpu)
    {
        string fullModel = Path.GetFullPath(modelPath);
        if (activeSession is not null
            && string.Equals(activeModelId, spec.Id, StringComparison.OrdinalIgnoreCase)
            && string.Equals(activeModelPath, fullModel, StringComparison.OrdinalIgnoreCase)
            && (!forceCpu || !activeUsingDirectMl))
        {
            return;
        }

        DisposeActiveSessionLocked();

        if (!forceCpu && gpuChoice.IsHardware && gpuChoice.DeviceId is { } gpuId)
        {
            try
            {
                using var dmlOpts = new SessionOptions
                {
                    // DirectML requires disabling memory pattern and using sequential execution.
                    EnableMemoryPattern = false,
                    ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                    GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
                };
                dmlOpts.AppendExecutionProvider_DML(gpuId);
                activeSession = new InferenceSession(fullModel, dmlOpts);
                activeUsingDirectMl = true;
                activeProviderName = $"DirectML · {gpuChoice.Description}";
            }
            catch
            {
                activeSession = CreateCpuSession(fullModel);
                activeUsingDirectMl = false;
                activeProviderName = "CPU (DirectML 回退)";
            }
        }
        else
        {
            activeSession = CreateCpuSession(fullModel);
            activeUsingDirectMl = false;
            activeProviderName = "CPU";
        }

        activeModelId = spec.Id;
        activeModelPath = fullModel;
        activeInputName = activeSession.InputMetadata.Keys.First();
        activeOutputName = activeSession.OutputMetadata.Keys.First();
    }

    private static InferenceSession CreateCpuSession(string modelPath)
    {
        int cpuThreads = Math.Max(1, Environment.ProcessorCount - 2);
        using var cpuOpts = new SessionOptions
        {
            EnableMemoryPattern = true,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = cpuThreads,
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL
        };
        return new InferenceSession(modelPath, cpuOpts);
    }

    private void ReleaseIdleSession()
    {
        if (IsDisposed) return;
        bool acquired;
        try
        {
            acquired = sessionGate.Wait(0);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (!acquired) return;
        try
        {
            DisposeActiveSessionLocked();
        }
        finally
        {
            sessionGate.Release();
        }
    }

    private void DisposeActiveSessionLocked()
    {
        activeSession?.Dispose();
        activeSession = null;
        activeModelId = null;
        activeModelPath = null;
        activeInputName = "";
        activeOutputName = "";
        activeProviderName = "";
        activeUsingDirectMl = false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposedFlag, 1) != 0) return;
        idleTimer.Dispose();
        if (sessionGate.Wait(TimeSpan.FromSeconds(2)))
        {
            try { DisposeActiveSessionLocked(); }
            finally { sessionGate.Release(); }
        }
        // Do not dispose sessionGate when Wait times out so an in-flight SeparateAsync can still Release() cleanly.
    }
}
