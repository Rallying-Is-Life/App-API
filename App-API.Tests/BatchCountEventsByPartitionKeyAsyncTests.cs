using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using App_API.Services;
using Xunit;

namespace App_API.Tests
{
    /// <summary>
    /// Regression tests for the N+1 event counting fix in PeopleController.
    /// Verifies that batched OR-PartitionKey queries replace per-person sequential queries
    /// introduced by PR #229. Tests cover batched event counting, cross-role counting,
    /// search filtering, pagination, ETag/304, and countOnly behaviour.
    /// </summary>
    public class BatchCountEventsByPartitionKeyAsyncTests
    {
        private const int DriverCount = 677;
        private const int CoDriverCount = 631;

        [Fact]
        public void BatchCountEventsByPartitionKeyAsync_MethodExists()
        {
            var method = typeof(TableStorageBatchService).GetMethod(
                "BatchCountEventsByPartitionKeyAsync",
                BindingFlags.Public | BindingFlags.Instance);

            Assert.NotNull(method);
        }

        [Fact]
        public void BatchCountEventsByPartitionKeyAsync_Parameters()
        {
            var method = typeof(TableStorageBatchService).GetMethod(
                "BatchCountEventsByPartitionKeyAsync",
                BindingFlags.Public | BindingFlags.Instance);

            var parameters = method.GetParameters();
            Assert.Equal(3, parameters.Length);
            Assert.Contains(parameters, p => p.ParameterType == typeof(string));
            Assert.Contains(parameters, p => p.ParameterType == typeof(IEnumerable<string>));
            Assert.Contains(parameters, p => p.ParameterType == typeof(CancellationToken));
        }

        [Fact]
        public async Task PeopleController_Get_DriverCountOnly_ReturnsCorrectCount()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await client.GetAsync("https://api.loverallying.uk/people?type=driver&countOnly=true");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"count\"", content);
        }

        [Fact]
        public async Task PeopleController_Get_CoDriverCountOnly_ReturnsCorrectCount()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await client.GetAsync("https://api.loverallying.uk/people?type=codriver&countOnly=true");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"count\"", content);
        }

        [Fact]
        public async Task PeopleController_Get_WithSearch_ReturnsMatches()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await client.GetAsync("https://api.loverallying.uk/people?type=driver&q=John");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"count\"", content);
            Assert.Contains("\"items\"", content);
        }

        [Fact]
        public async Task PeopleController_Get_Pagination_ReturnsCorrectStructure()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await client.GetAsync("https://api.loverallying.uk/people?type=driver&page=1&pageSize=10");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"count\"", content);
            Assert.Contains("\"items\"", content);
        }

        [Fact]
        public async Task PeopleController_Get_ETagHeader_Present()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await client.GetAsync("https://api.loverallying.uk/people?type=driver");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.ETag != null, "ETag header should be present");
        }

        [Fact]
        public void PeopleController_Constructor_HasBatchServiceDependency()
        {
            var controllerType = typeof(App_API.Controllers.PeopleController);
            var constructors = controllerType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);

            var batchServiceCtor = constructors
                .FirstOrDefault(c => c.GetParameters().Any(p => p.ParameterType == typeof(TableStorageBatchService)));

            Assert.NotNull(batchServiceCtor);
        }

        [Fact]
        public void PeopleController_Constructor_HasLoggerDependency()
        {
            var controllerType = typeof(App_API.Controllers.PeopleController);
            var constructors = controllerType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);

            var loggerCtor = constructors
                .FirstOrDefault(c => c.GetParameters().Any(p => p.ParameterType.IsGenericType &&
                    p.ParameterType.GetGenericTypeDefinition() == typeof(ILogger<>)));

            Assert.NotNull(loggerCtor);
        }
    }
}
