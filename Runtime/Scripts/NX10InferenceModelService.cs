using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Unity.InferenceEngine;
using UnityEngine;
using UnityEngine.Networking;

namespace NX10Legacy
{
    public readonly struct NX10InferenceInputSummary
    {
        public string Name { get; }
        public int Length { get; }
        public float? ScalarValue { get; }

        public NX10InferenceInputSummary(string name, int length, float? scalarValue = null)
        {
            Name = name;
            Length = length;
            ScalarValue = scalarValue;
        }
    }

    public class NX10InferenceModelService : IDisposable
    {
        private Model _runtimeModel;
        private Worker _worker;
        private readonly BackendType _backendType;
        private readonly string _cacheDirectory;
        private readonly HashSet<string> _modelInputNames = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<string> _lastBoundInputNames = new List<string>();

        public bool IsReady => _worker != null;
        public string CacheDirectory => _cacheDirectory;
        public IReadOnlyCollection<string> ModelInputNames => _modelInputNames;
        public IReadOnlyList<string> LastBoundInputNames => _lastBoundInputNames;
        internal ISet<string> ModelInputNameSet => _modelInputNames;

        public bool HasInput(string inputName) =>
            !string.IsNullOrEmpty(inputName) && _modelInputNames.Contains(inputName);

        public event Action<float> OnDownloadProgress;
        public event Action OnModelLoaded;
        public event Action<string> OnError;

        public NX10InferenceModelService(
            BackendType backendType = BackendType.GPUCompute,
            string subfolder = "ModelCache")
        {
            _backendType = backendType;
            _cacheDirectory = Path.Combine(Application.persistentDataPath, subfolder);

            if (!Directory.Exists(_cacheDirectory))
            {
                Directory.CreateDirectory(_cacheDirectory);
            }
        }

        /// <summary>
        /// Downloads the model from a remote URL to persistent storage (if not already cached)
        /// and initializes the inference worker.
        /// </summary>
        public async Task<bool> LoadFromUrlAsync(
            string url,
            string fileName = null,
            bool forceRedownload = false,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                OnError?.Invoke("Model URL cannot be null or empty.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = ExtractFileNameFromUrl(url);
            }

            string targetPath = Path.Combine(_cacheDirectory, fileName);

            try
            {
                CleanupCacheExcept(fileName);

                if (forceRedownload || !File.Exists(targetPath))
                {
                    await DownloadModelFileAsync(url, targetPath, ct);
                }

                LoadFromFile(targetPath);
                OnModelLoaded?.Invoke();
                return true;
            }
            catch (OperationCanceledException)
            {
                OnError?.Invoke("Model download/loading was cancelled.");
                return false;
            }
            catch (Exception ex)
            {
                OnError?.Invoke($"Failed to load model from URL: {ex.Message}");
                return false;
            }
        }

        private void CleanupCacheExcept(string keepFileName)
        {
            if (!Directory.Exists(_cacheDirectory)) return;

            var dirInfo = new DirectoryInfo(_cacheDirectory);

            foreach (FileInfo file in dirInfo.GetFiles())
            {
                if (!string.Equals(file.Name, keepFileName, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        file.Delete();
                    }
                    catch (Exception ex)
                    {
                        UnityEngine.Debug.LogWarning($"[NX10] Could not delete old cache file {file.Name}: {ex.Message}");
                    }
                }
            }

            foreach (DirectoryInfo subDir in dirInfo.GetDirectories())
            {
                try
                {
                    subDir.Delete(true);
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogWarning($"[NX10] Could not delete directory {subDir.Name}: {ex.Message}");
                }
            }
        }


        public void LoadFromFile(string filePath)
        {
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException($"Model file not found at: {filePath}");
            }

            Dispose();
            _runtimeModel = ModelLoader.Load(filePath);
            if (_runtimeModel?.inputs != null)
            {
                for (int i = 0; i < _runtimeModel.inputs.Count; i++)
                {
                    string inputName = _runtimeModel.inputs[i].name;
                    if (!string.IsNullOrEmpty(inputName))
                    {
                        _modelInputNames.Add(inputName);
                    }
                }
            }
            _worker = new Worker(_runtimeModel, _backendType);
        }

        public IEnumerator Predict(
            Action<float[]> onComplete,
            float maxMsPerFrame = 2.0f,
            Dictionary<string,Tensor> inputTensors = null,
            string outputName = null)
        {
            if (_worker == null)
                throw new InvalidOperationException("Worker is not initialized.");

            _lastBoundInputNames.Clear();

            if (inputTensors != null)
            {
                if (_runtimeModel?.inputs != null && _runtimeModel.inputs.Count > 0)
                {
                    for (int i = 0; i < _runtimeModel.inputs.Count; i++)
                    {
                        string expectedName = _runtimeModel.inputs[i].name;
                        if (string.IsNullOrEmpty(expectedName))
                            continue;

                        if (inputTensors.TryGetValue(expectedName, out Tensor tensor) && tensor != null)
                        {
                            _worker.SetInput(expectedName, tensor);
                            _lastBoundInputNames.Add(expectedName);
                        }
                        else
                        {
                            UnityEngine.Debug.LogWarning($"[NX10] Loaded model expects input '{expectedName}', which was not provided.");
                        }
                    }
                }
                else
                {
                    foreach (var kvp in inputTensors)
                    {
                        if (kvp.Value != null)
                        {
                            _worker.SetInput(kvp.Key, kvp.Value);
                            _lastBoundInputNames.Add(kvp.Key);
                        }
                    }
                }
            }

            IEnumerator executor = _worker.ScheduleIterable();

            var stopwatch = new Stopwatch();

            while (executor.MoveNext())
            {
                if (!stopwatch.IsRunning)
                {
                    stopwatch.Start();
                }

                if (stopwatch.ElapsedMilliseconds >= maxMsPerFrame)
                {
                    stopwatch.Reset();
                    yield return null; 
                }
            }

            Tensor<float> output = string.IsNullOrEmpty(outputName)
                ? _worker.PeekOutput() as Tensor<float>
                : _worker.PeekOutput(outputName) as Tensor<float>;

            float[] results = null;
            if(output != null)
            {
                results = output.DownloadToArray();
                output.Dispose();
            }

            onComplete?.Invoke(results);
        }

        private async Task DownloadModelFileAsync(string url, string destinationPath, CancellationToken ct)
        {
            using var request = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET);
            request.downloadHandler = new DownloadHandlerFile(destinationPath);

            var operation = request.SendWebRequest();

            while (!operation.isDone)
            {
                ct.ThrowIfCancellationRequested();
                OnDownloadProgress?.Invoke(operation.progress);
                await Task.Yield();
            }

            if (request.result != UnityWebRequest.Result.Success)
            {
                if (File.Exists(destinationPath))
                {
                    File.Delete(destinationPath);
                }
                throw new IOException($"Download failed ({request.responseCode}): {request.error}");
            }

            OnDownloadProgress?.Invoke(1.0f);
        }

        private static string ExtractFileNameFromUrl(string url)
        {
            try
            {
                var uri = new Uri(url);
                string leaf = Path.GetFileName(uri.LocalPath);
                if (!string.IsNullOrEmpty(leaf) && (leaf.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase) || leaf.EndsWith(".sentis", StringComparison.OrdinalIgnoreCase)))
                {
                    return leaf;
                }
            }
            catch { }

            return "downloaded_model.onnx";
        }

        public void ClearCache()
        {
            if (Directory.Exists(_cacheDirectory))
            {
                Directory.Delete(_cacheDirectory, true);
                Directory.CreateDirectory(_cacheDirectory);
            }
        }

        public void Dispose()
        {
            _worker?.Dispose();
            _worker = null;
            _runtimeModel = null;
            _modelInputNames.Clear();
            _lastBoundInputNames.Clear();
        }
    }
}