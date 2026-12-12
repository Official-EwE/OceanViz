using System;
using System.Collections;
using System.IO;
using UnityEngine;
using UnityEngine.Networking;

namespace OceanViz3
{
    /// <summary>
    /// One cancellable web download at a time for public seabed data, advanced as a coroutine step.
    /// A failed, oversized or cancelled request throws, so callers decide whether that stops generation.
    /// </summary>
    public sealed class PublicDataRequest
    {
        private UnityWebRequest activeRequest;

        public void Cancel()
        {
            if (activeRequest != null) activeRequest.Abort();
        }

        public IEnumerator Fetch(string url, string label, int timeoutSeconds, int maximumBytes,
            Action<float, string> progress, Action<byte[]> completed)
        {
            Debug.Assert(activeRequest == null, "Only one public data download may run at once per request object.");
            Debug.Assert(progress != null && completed != null, "A public data download requires progress and completion callbacks.");
            using (UnityWebRequest request = UnityWebRequest.Get(url))
            {
                activeRequest = request;
                request.timeout = timeoutSeconds;
                try
                {
                    UnityWebRequestAsyncOperation operation = request.SendWebRequest();
                    while (!operation.isDone)
                    {
                        if (request.downloadedBytes > (ulong)maximumBytes)
                            throw new InvalidDataException(label + " exceeded the " + (maximumBytes / 1024) + " KB response limit.");
                        progress(Mathf.Clamp01(request.downloadProgress), label + " (" + (request.downloadedBytes / 1024) + " KB)");
                        yield return null;
                    }
                    if (request.result == UnityWebRequest.Result.ProtocolError)
                        throw new IOException(label + " failed: the server answered with error " + request.responseCode +
                            " (" + request.error + "), so the service is probably down for maintenance or has moved.");
                    if (request.result != UnityWebRequest.Result.Success)
                        throw new IOException(label + " failed: the server could not be reached (" + request.error + ").");
                    if (request.downloadedBytes > (ulong)maximumBytes) throw new InvalidDataException(label + " response is too large.");
                    completed(request.downloadHandler.data);
                }
                finally
                {
                    if (!request.isDone) request.Abort();
                    activeRequest = null;
                }
            }
        }
    }
}
