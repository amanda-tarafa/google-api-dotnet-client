/*
Copyright 2026 Google Inc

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

using Google.Apis.Http;
using Google.Apis.Services;
using Google.Apis.Tests.Mocks;
using Google.Apis.Upload;
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Google.Apis.Tests.Apis.Upload;

public class ResumableUploadUriValidationTest
{
    private const int ChunkSize = ResumableUpload.MinimumChunkSize;

    private static byte[] CreatePayload(int length)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
        {
            data[i] = (byte)(i % 251);
        }
        return data;
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    public async Task InitiationRedirect_FailsFastWithoutContactingTargetOrigin(int statusCode)
    {
        var handler = new RecordingHttpMessageHandler(req =>
        {
            if (req.RequestUri.Host == "origin-a.example")
            {
                return RecordingHttpMessageHandler.CreateRedirect(
                    statusCode,
                    "https://origin-b.example/upload?session=s1",
                    "<html>Moved to https://origin-b.example/upload?session=s1</html>");
            }
            return RecordingHttpMessageHandler.CreateOkJson();
        });

        using var service = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(handler) },
            "https://origin-a.example/");
        var uploader = new TestUpload(service, "files", "POST", new MemoryStream(CreatePayload(1024)), "application/octet-stream", ChunkSize);

        var progress = await uploader.UploadAsync();

        Assert.Equal(UploadStatus.Failed, progress.Status);
        var ex = Assert.IsType<GoogleApiException>(progress.Exception);
        Assert.Equal((HttpStatusCode)statusCode, ex.HttpStatusCode);
        Assert.Single(handler.Requests);
        Assert.Equal("origin-a.example", handler.Requests[0].RequestUri.Host);
    }

    [Fact]
    public async Task Initiation200WithCrossOriginOrUserInfoLocation_RejectedWithoutPut()
    {
        var handler = new RecordingHttpMessageHandler(_ =>
            CreateOkWithLocation("https://origin-b.example/upload?tok=q1"));

        using var service = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(handler) },
            "https://origin-a.example/");
        var uploader = new TestUpload(service, "files", "POST", new MemoryStream(CreatePayload(1024)), "application/octet-stream", ChunkSize);

        var progress = await uploader.UploadAsync();

        Assert.Equal(UploadStatus.Failed, progress.Status);
        var ex = Assert.IsType<InvalidOperationException>(progress.Exception);
        Assert.Single(handler.Requests);
        Assert.DoesNotContain("tok=q1", ex.Message);

        // UserInfo in Location
        var userInfoHandler = new RecordingHttpMessageHandler(_ =>
            CreateOkWithLocation("https://user:cred@origin-a.example/upload?tok=q2"));
        using var serviceUserInfo = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(userInfoHandler) },
            "https://origin-a.example/");
        var uploaderUserInfo = new TestUpload(serviceUserInfo, "files", "POST", new MemoryStream(CreatePayload(1024)), "application/octet-stream", ChunkSize);

        var progressUserInfo = await uploaderUserInfo.UploadAsync();
        Assert.Equal(UploadStatus.Failed, progressUserInfo.Status);
        var userInfoEx = Assert.IsType<InvalidOperationException>(progressUserInfo.Exception);
        Assert.Single(userInfoHandler.Requests);
        Assert.DoesNotContain("user:cred", userInfoEx.Message);
        Assert.DoesNotContain("tok=q2", userInfoEx.Message);
    }

    [Fact]
    public async Task Initiation200WithRelativeLocation_ResolvesAgainstInitiationOriginAndCompletes()
    {
        var handler = new RecordingHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post)
            {
                return CreateOkWithLocation("/upload/session-1");
            }
            return RecordingHttpMessageHandler.CreateOkJson();
        });

        using var service = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(handler) },
            "https://origin-a.example/");
        var uploader = new TestUpload(service, "files", "POST", new MemoryStream(CreatePayload(1024)), "application/octet-stream", ChunkSize);

        var progress = await uploader.UploadAsync();

        Assert.Null(progress.Exception);
        Assert.Equal(UploadStatus.Completed, progress.Status);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Put, handler.Requests[1].Method);
        Assert.Equal("https://origin-a.example/upload/session-1", handler.Requests[1].RequestUri.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://origin-a.example/", "https://origin-a.example/upload?id=1", true)]
    [InlineData("https://origin-a.example/", "http://origin-a.example/upload?id=1", false)]
    [InlineData("https://origin-a.example/", "https://origin-b.example/upload?id=1", false)]
    [InlineData("https://origin-a.example/", "https://origin-a.example:8443/upload?id=1", false)]
    [InlineData("https://origin-a.example/", "https://origin-a.example:0/upload?id=1", false)]
    [InlineData("http://127.0.0.1/", "http://127.0.0.1:0/upload?id=1", false)]
    [InlineData("https://origin-a.example/", "ftp://origin-a.example/upload", false)]
    [InlineData("https://origin-a.example/", "file:///upload", false)]
    [InlineData("https://origin-a.example/", "https://user:cred@origin-a.example/upload?tok=val", false)]
    [InlineData("http://127.0.0.1:8080/", "http://localhost:8080/upload?id=1", true)]
    [InlineData("http://localhost:8080/", "http://127.0.0.1:8080/upload?id=1", true)]
    [InlineData("http://127.0.0.1:8080/", "http://[::1]:8080/upload?id=1", true)]
    [InlineData("http://127.0.0.1:8080/", "http://localhost:9090/upload?id=1", false)]
    [InlineData("https://127.0.0.1:8443/", "https://localhost:8443/upload?id=1", false)]
    public async Task InitiationLocationValidation_Matrix(string baseUri, string locationHeader, bool shouldAccept)
    {
        var handler = new InitiationAndUploadMockHandler(locationHeader);
        using var service = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(handler) },
            baseUri);
        var uploader = new TestUpload(service, "files", "POST", new MemoryStream(CreatePayload(512)), "application/octet-stream", ChunkSize);

        var progress = await uploader.UploadAsync();

        if (shouldAccept)
        {
            Assert.Equal(UploadStatus.Completed, progress.Status);
            Assert.Equal(2, handler.Calls);
        }
        else
        {
            Assert.Equal(UploadStatus.Failed, progress.Status);
            Assert.IsType<InvalidOperationException>(progress.Exception);
            Assert.Equal(1, handler.Calls);
            Assert.DoesNotContain("user:cred", progress.Exception.Message);
            Assert.DoesNotContain("tok=val", progress.Exception.Message);
        }
    }

    [Fact]
    public async Task InitiateSessionAsync_MissingLocation_ThrowsInvalidOperationException()
    {
        var handler = new InitiationAndUploadMockHandler(locationHeader: null);
        using var service = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(handler) },
            "https://origin-a.example/");
        var uploader = new TestUpload(service, "files", "POST", new MemoryStream(CreatePayload(512)), "application/octet-stream", ChunkSize);

        await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.InitiateSessionAsync());
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task InitiateSessionAsync_CrossOriginLocation_ThrowsInvalidOperationException()
    {
        var handler = new InitiationAndUploadMockHandler("https://origin-b.example/upload?tok=1");
        using var service = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(handler) },
            "https://origin-a.example/");
        var uploader = new TestUpload(service, "files", "POST", new MemoryStream(CreatePayload(512)), "application/octet-stream", ChunkSize);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.InitiateSessionAsync());
        Assert.DoesNotContain("tok=1", ex.Message);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task InitiateSessionAsync_ClonedResponseRequestUriCrossOrigin_Rejected()
    {
        var handler = new ClonedRequestRedirectMockHandler(
            clonedUri: new Uri("https://origin-b.example/redirected"),
            locationUri: new Uri("https://origin-a.example/upload"));
        using var service = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(handler) },
            "https://origin-a.example/");
        var uploader = new TestUpload(service, "files", "POST", new MemoryStream(CreatePayload(512)), "application/octet-stream", ChunkSize);

        await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.InitiateSessionAsync());
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task InitiateSessionAsync_MutatedRequestUriCrossOrigin_Rejected()
    {
        var handler = new MutatedRequestRedirectMockHandler(
            mutatedUri: new Uri("https://origin-b.example/redirected"),
            locationUri: new Uri("https://origin-a.example/upload"));
        using var service = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(handler) },
            "https://origin-a.example/");
        var uploader = new TestUpload(service, "files", "POST", new MemoryStream(CreatePayload(512)), "application/octet-stream", ChunkSize);

        await Assert.ThrowsAsync<InvalidOperationException>(() => uploader.InitiateSessionAsync());
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task CreateFromUploadUri_RejectsInvalidUris_AndEnforcesExpectedBaseUriOnResume()
    {
        var invalidCreationUris = new[]
        {
            new Uri("/relative/upload", UriKind.Relative),
            new Uri("ftp://origin-a.example/upload"),
            new Uri("file:///upload"),
            new Uri("https://origin-a.example:0/upload"),
            new Uri("https://user:cred@origin-a.example/upload?tok=q1"),
        };

        foreach (var badUri in invalidCreationUris)
        {
            var ex = Assert.Throws<ArgumentException>(() =>
                ResumableUpload.CreateFromUploadUri(badUri, new MemoryStream(CreatePayload(128))));
            Assert.DoesNotContain("user:cred", ex.Message);
            Assert.DoesNotContain("tok=q1", ex.Message);
        }

        var handler = new CountingStubHandler();
        using var inner = new ConfigurableHttpClient(new ConfigurableMessageHandler(handler));
        var options = new ResumableUploadOptions { HttpClient = inner };

        var uploader = ResumableUpload.CreateFromUploadUri(
            new Uri("https://origin-a.example/upload?id=1"),
            new MemoryStream(CreatePayload(512)),
            options);

        await Assert.ThrowsAsync<ArgumentException>(() => uploader.ResumeAsync(new Uri("https://origin-b.example/upload?id=2")));
        await Assert.ThrowsAsync<ArgumentException>(() => uploader.ResumeAsync(new Uri("http://origin-a.example/upload?id=2")));
        await Assert.ThrowsAsync<ArgumentException>(() => uploader.ResumeAsync(new Uri("https://origin-a.example:0/upload?id=2")));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ResumeAsyncWithUri_RejectsInvalidCrossOriginAndUserInfoUriBeforeNetworkCallsAndPreservesState()
    {
        int calls = 0;
        var handler = new RecordingHttpMessageHandler(req =>
        {
            calls++;
            if (req.Method == HttpMethod.Post)
            {
                return CreateOkWithLocation("https://origin-a.example/upload");
            }
            if (calls == 2)
            {
                return RecordingHttpMessageHandler.CreateResponse(HttpStatusCode.NotFound);
            }
            if (req.Headers.TryGetValue("Content-Range", out var cr) && cr.StartsWith("bytes */", StringComparison.Ordinal))
            {
                return RecordingHttpMessageHandler.CreateResponse((HttpStatusCode)308);
            }
            return RecordingHttpMessageHandler.CreateOkJson();
        });

        using var service = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(handler) },
            "https://origin-a.example/");
        var uploader = new TestUpload(service, "files", "POST", new MemoryStream(CreatePayload(512)), "application/octet-stream", ChunkSize);

        var initialProgress = await uploader.UploadAsync();
        Assert.Equal(UploadStatus.Failed, initialProgress.Status);
        Assert.Equal(2, handler.Requests.Count);

        var invalidUris = new[]
        {
            new Uri("/relative/upload", UriKind.Relative),
            new Uri("ftp://origin-a.example/upload"),
            new Uri("https://origin-a.example:0/upload"),
            new Uri("https://origin-b.example/upload?tok=q"),
            new Uri("https://user:cred@origin-a.example/upload?tok=q"),
        };

        foreach (var badUri in invalidUris)
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => uploader.ResumeAsync(badUri));
            Assert.DoesNotContain("user:cred", ex.Message);
            Assert.DoesNotContain("tok=q", ex.Message);
        }

        Assert.Equal(2, handler.Requests.Count);

        var resumed = await uploader.ResumeAsync();
        Assert.Equal(UploadStatus.Completed, resumed.Status);
        Assert.Equal(4, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("origin-a.example", r.RequestUri.Host));
    }

    [Fact]
    public async Task ResumeAsyncWithUri_RejectsHttpSchemeAgainstHttpsService()
    {
        var handler = new CountingStubHandler();
        using var service = new MockClientService(
            new BaseClientService.Initializer { HttpClientFactory = new MockHttpClientFactory(handler) },
            "https://origin-a.example/");
        var uploader = new TestUpload(service, "files", "POST", new MemoryStream(CreatePayload(512)), "application/octet-stream", ChunkSize);

        await Assert.ThrowsAsync<ArgumentException>(() => uploader.ResumeAsync(new Uri("http://origin-a.example/upload")));
        Assert.Equal(0, handler.Calls);
    }

    private static HttpResponseMessage CreateOkWithLocation(string location)
    {
        var resp = RecordingHttpMessageHandler.CreateOkJson();
        resp.Headers.TryAddWithoutValidation("Location", location);
        return resp;
    }

    private sealed class TestUpload : ResumableUpload<object>
    {
        public TestUpload(IClientService service, string path, string httpMethod, Stream contentStream, string contentType, int chunkSize)
            : base(service, path, httpMethod, contentStream, contentType)
        {
            this.chunkSize = chunkSize;
        }
    }

    private sealed class CountingStubHandler : CountableMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsyncCore(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }

    private sealed class ClonedRequestRedirectMockHandler : CountableMessageHandler
    {
        private readonly Uri _clonedUri;
        private readonly Uri _locationUri;

        public ClonedRequestRedirectMockHandler(Uri clonedUri, Uri locationUri)
        {
            _clonedUri = clonedUri;
            _locationUri = locationUri;
        }

        protected override Task<HttpResponseMessage> SendAsyncCore(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(request.Method, _clonedUri)
            };
            response.Headers.Location = _locationUri;
            return Task.FromResult(response);
        }
    }

    private sealed class MutatedRequestRedirectMockHandler : CountableMessageHandler
    {
        private readonly Uri _mutatedUri;
        private readonly Uri _locationUri;

        public MutatedRequestRedirectMockHandler(Uri mutatedUri, Uri locationUri)
        {
            _mutatedUri = mutatedUri;
            _locationUri = locationUri;
        }

        protected override Task<HttpResponseMessage> SendAsyncCore(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = _mutatedUri;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request
            };
            response.Headers.Location = _locationUri;
            return Task.FromResult(response);
        }
    }

    private sealed class InitiationAndUploadMockHandler : CountableMessageHandler
    {
        private readonly string _locationHeader;

        public InitiationAndUploadMockHandler(string locationHeader) => _locationHeader = locationHeader;

        protected override Task<HttpResponseMessage> SendAsyncCore(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            if (Calls == 1 && _locationHeader != null)
            {
                response.Headers.TryAddWithoutValidation("Location", _locationHeader);
            }
            return Task.FromResult(response);
        }
    }
}
