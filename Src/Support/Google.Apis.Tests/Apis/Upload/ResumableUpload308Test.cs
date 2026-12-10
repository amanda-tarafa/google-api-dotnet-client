/*
Copyright 2026 Google LLC

Licensed under the Apache License, Version 2.0 (the "License");
you may not use this file except in compliance with the License.
You may obtain a copy of the License at

    https://www.apache.org/licenses/LICENSE-2.0

Unless required by applicable law or agreed to in writing, software
distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
See the License for the specific language governing permissions and
limitations under the License.
*/

using Google.Apis.Services;
using Google.Apis.Tests.Mocks;
using Google.Apis.Upload;
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Google.Apis.Tests.Apis.Upload;

public class ResumableUpload308Test
{
    private const int ChunkSize = ResumableUpload.MinimumChunkSize;

    [Theory]
    [CombinatorialData]
    public async Task DirectChunkPut_InvalidOrNonAdvancing308_FailsFast(
        [CombinatorialValues("RangeLess", "ZeroProgress", "Regressed", "OutOfRange", "Finalizing308", "Malformed")] string mode,
        [CombinatorialValues(true, false)] bool knownSize)
    {
        int totalSize = ChunkSize * 2;
        int putCount = 0;

        var handler = new StubMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                var initResp = new HttpResponseMessage(HttpStatusCode.OK);
                initResp.Headers.Location = new Uri("https://testexample.google.com/upload");
                return initResp;
            }

            putCount++;
            var resp = new HttpResponseMessage((HttpStatusCode)308);
            switch (mode)
            {
                case "RangeLess":
                    break;
                case "ZeroProgress":
                    resp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{ChunkSize - 1}");
                    break;
                case "Regressed":
                    int end = putCount == 1 ? ChunkSize - 1 : ChunkSize - 10;
                    resp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{end}");
                    break;
                case "OutOfRange":
                    resp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{ChunkSize + 50}");
                    break;
                case "Finalizing308":
                    int finalEnd = putCount == 1 ? ChunkSize - 1 : totalSize - 1;
                    resp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{finalEnd}");
                    break;
                case "Malformed":
                    resp.Headers.TryAddWithoutValidation("Range", "bytes=invalid-range");
                    break;
            }
            return resp;
        });

        byte[] payload = CreatePayload(totalSize);
        using Stream content = knownSize ? new MemoryStream(payload) : new UnknownSizeMemoryStream(payload);
        using var service = new MockClientService(new BaseClientService.Initializer
        {
            HttpClientFactory = new MockHttpClientFactory(handler)
        });
        var uploader = new TestUpload(service, "files", "POST", content, "application/octet-stream", ChunkSize);

        var progress = await uploader.UploadAsync();

        Assert.Equal(UploadStatus.Failed, progress.Status);
        Assert.IsType<InvalidOperationException>(progress.Exception);
        int expectedPuts = (mode == "ZeroProgress" || mode == "Regressed" || mode == "Finalizing308") ? 2 : 1;
        Assert.Equal(expectedPuts, putCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ZeroByteUpload_Any308_FailsFast(bool includeRangeHeader)
    {
        int putCount = 0;
        var handler = new StubMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                var initResp = new HttpResponseMessage(HttpStatusCode.OK);
                initResp.Headers.Location = new Uri("https://testexample.google.com/upload");
                return initResp;
            }

            putCount++;
            var resp = new HttpResponseMessage((HttpStatusCode)308);
            if (includeRangeHeader)
            {
                resp.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
            }
            return resp;
        });

        using var service = new MockClientService(new BaseClientService.Initializer
        {
            HttpClientFactory = new MockHttpClientFactory(handler)
        });
        using var content = new MemoryStream(Array.Empty<byte>());
        var uploader = new TestUpload(service, "files", "POST", content, "application/octet-stream", ChunkSize);

        var progress = await uploader.UploadAsync();

        Assert.Equal(UploadStatus.Failed, progress.Status);
        var ex = Assert.IsType<InvalidOperationException>(progress.Exception);
        Assert.Contains("zero-byte", ex.Message);
        Assert.Equal(1, putCount);
    }

    [Fact]
    public async Task ServiceUnavailable503_ThenStatusQueryRangeLess308_RecoversCleanly()
    {
        int chunkPutAttempts = 0;
        int statusQueries = 0;

        var handler = new StubMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                var initResp = new HttpResponseMessage(HttpStatusCode.OK);
                initResp.Headers.Location = new Uri("https://testexample.google.com/upload");
                return initResp;
            }

            if (req.Content?.Headers.TryGetValues("Content-Range", out var crValues) == true &&
                crValues.Any(v => v.StartsWith("bytes */", StringComparison.Ordinal)))
            {
                statusQueries++;
                return new HttpResponseMessage((HttpStatusCode)308);
            }

            chunkPutAttempts++;
            if (chunkPutAttempts == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            if (chunkPutAttempts == 2)
            {
                var resp = new HttpResponseMessage((HttpStatusCode)308);
                resp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{ChunkSize - 1}");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var service = new MockClientService(new BaseClientService.Initializer
        {
            HttpClientFactory = new MockHttpClientFactory(handler)
        });
        int totalSize = ChunkSize + 100;
        using var content = new MemoryStream(CreatePayload(totalSize));
        var uploader = new TestUpload(service, "files", "POST", content, "application/octet-stream", ChunkSize);

        var progress = await uploader.UploadAsync();

        Assert.Equal(UploadStatus.Completed, progress.Status);
        Assert.Null(progress.Exception);
        Assert.Equal(totalSize, progress.BytesSent);
        Assert.Equal(1, statusQueries);
        Assert.Equal(3, chunkPutAttempts);
    }

    [Fact]
    public async Task ResumeAsync_StatusQueryRangeLess308_RecoversCleanly()
    {
        int statusQueries = 0;
        int chunkPutAttempts = 0;

        var handler = new StubMessageHandler(req =>
        {
            if (req.Content?.Headers.TryGetValues("Content-Range", out var crValues) == true &&
                crValues.Any(v => v.StartsWith("bytes */", StringComparison.Ordinal)))
            {
                statusQueries++;
                return new HttpResponseMessage((HttpStatusCode)308);
            }

            chunkPutAttempts++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var service = new MockClientService(new BaseClientService.Initializer
        {
            HttpClientFactory = new MockHttpClientFactory(handler)
        });
        byte[] payload = CreatePayload(100);
        using var content = new MemoryStream(payload);
        var uploader = new TestUpload(service, "files", "POST", content, "application/octet-stream", ChunkSize);

        var progress = await uploader.ResumeAsync(new Uri("https://testexample.google.com/upload"));

        Assert.Equal(UploadStatus.Completed, progress.Status);
        Assert.Null(progress.Exception);
        Assert.Equal(100, progress.BytesSent);
        Assert.Equal(1, statusQueries);
        Assert.Equal(1, chunkPutAttempts);
    }

    [Fact]
    public async Task StatusQuery308_RegressingRange_FailsFast()
    {
        int chunkPutAttempts = 0;
        int statusQueries = 0;

        var handler = new StubMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                var initResp = new HttpResponseMessage(HttpStatusCode.OK);
                initResp.Headers.Location = new Uri("https://testexample.google.com/upload");
                return initResp;
            }

            if (req.Content?.Headers.TryGetValues("Content-Range", out var crValues) == true &&
                crValues.Any(v => v.StartsWith("bytes */", StringComparison.Ordinal)))
            {
                statusQueries++;
                var resp = new HttpResponseMessage((HttpStatusCode)308);
                resp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{ChunkSize - 10}");
                return resp;
            }

            chunkPutAttempts++;
            if (chunkPutAttempts == 1)
            {
                var resp = new HttpResponseMessage((HttpStatusCode)308);
                resp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{ChunkSize - 1}");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        using var service = new MockClientService(new BaseClientService.Initializer
        {
            HttpClientFactory = new MockHttpClientFactory(handler)
        });
        using var content = new MemoryStream(CreatePayload(ChunkSize * 2));
        var uploader = new TestUpload(service, "files", "POST", content, "application/octet-stream", ChunkSize);

        var progress = await uploader.UploadAsync();

        Assert.Equal(UploadStatus.Failed, progress.Status);
        var ex = Assert.IsType<InvalidOperationException>(progress.Exception);
        Assert.Contains("regressed", ex.Message);
        Assert.Equal(1, statusQueries);
        Assert.Equal(2, chunkPutAttempts);
    }

    [Fact]
    public async Task ResumeAsync_StatusQuery308_CompletedStreamLength_FailsFast()
    {
        int totalSize = ChunkSize + 100;
        var handler = new StubMessageHandler(_ =>
        {
            var resp = new HttpResponseMessage((HttpStatusCode)308);
            resp.Headers.TryAddWithoutValidation("Range", $"bytes=0-{totalSize - 1}");
            return resp;
        });

        using var service = new MockClientService(new BaseClientService.Initializer
        {
            HttpClientFactory = new MockHttpClientFactory(handler)
        });
        using var content = new MemoryStream(CreatePayload(totalSize));
        var uploader = new TestUpload(service, "files", "POST", content, "application/octet-stream", ChunkSize);

        var progress = await uploader.ResumeAsync(new Uri("https://testexample.google.com/upload"));

        Assert.Equal(UploadStatus.Failed, progress.Status);
        var ex = Assert.IsType<InvalidOperationException>(progress.Exception);
        Assert.Contains("completed upload", ex.Message);
    }

    [Theory]
    [InlineData("bytes=0-")]
    [InlineData("bytes 0-")]
    public async Task AdvancingChunks_AcceptsEqualsAndSpaceRangeFormats(string rangePrefix)
    {
        int totalSize = ChunkSize + 100;
        int putCount = 0;

        var handler = new StubMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                var initResp = new HttpResponseMessage(HttpStatusCode.OK);
                initResp.Headers.Location = new Uri("https://testexample.google.com/upload");
                return initResp;
            }

            putCount++;
            if (putCount == 1)
            {
                var resp = new HttpResponseMessage((HttpStatusCode)308);
                resp.Headers.TryAddWithoutValidation("Range", $"{rangePrefix}{ChunkSize - 1}");
                return resp;
            }
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using var service = new MockClientService(new BaseClientService.Initializer
        {
            HttpClientFactory = new MockHttpClientFactory(handler)
        });
        using var content = new MemoryStream(CreatePayload(totalSize));
        var uploader = new TestUpload(service, "files", "POST", content, "application/octet-stream", ChunkSize);

        var progress = await uploader.UploadAsync();

        Assert.Null(progress.Exception);
        Assert.Equal(UploadStatus.Completed, progress.Status);
        Assert.Equal(2, putCount);
    }

    private static byte[] CreatePayload(int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < length; i++)
        {
            bytes[i] = (byte)(i & 0xFF);
        }
        return bytes;
    }

    private sealed class TestUpload : ResumableUpload<object>
    {
        public TestUpload(IClientService service, string path, string httpMethod, Stream contentStream, string contentType, int chunkSize)
            : base(service, path, httpMethod, contentStream, contentType)
        {
            this.chunkSize = chunkSize;
        }
    }

    private sealed class UnknownSizeMemoryStream : MemoryStream
    {
        public UnknownSizeMemoryStream(byte[] buffer) : base(buffer) { }
        public override bool CanSeek => false;
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
        public override long Position
        {
            get => base.Position;
            set => throw new NotSupportedException();
        }
    }

    private sealed class StubMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_handler(request));
    }
}
