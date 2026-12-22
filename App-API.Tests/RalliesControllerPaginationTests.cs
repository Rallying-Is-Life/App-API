using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace App_API.Tests
{
    /// <summary>
    /// Regression tests for the RalliesController pagination fix.
    /// Verifies that page parameter is correctly applied and different pages return different content.
    /// Related to: Bug fix for pagination not working (page parameter was ignored).
    /// </summary>
    public class RalliesControllerPaginationTests
    {
        private const string BaseUrl = "https://dev-rallyingislife-api.azurewebsites.net";
        // Use production API for some tests if dev is not available
        private const string ProdBaseUrl = "https://api.loverallying.uk";

        [Fact]
        public async Task RalliesController_Get_Page1_ReturnsItems()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await client.GetAsync($"{BaseUrl}/rallies?page=1&pageSize=5");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"count\"", content);
            Assert.Contains("\"items\"", content);

            var result = JsonSerializer.Deserialize<RalliesResponse>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(result);
            Assert.True(result.count >= 0);
            Assert.NotNull(result.items);
            Assert.True(result.items.Count <= 5);
        }

        [Fact]
        public async Task RalliesController_Get_Page2_ReturnsDifferentItemsThanPage1()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

            // Get page 1
            var response1 = await client.GetAsync($"{BaseUrl}/rallies?page=1&pageSize=5");
            Assert.Equal(HttpStatusCode.OK, response1.StatusCode);
            var content1 = await response1.Content.ReadAsStringAsync();
            var result1 = JsonSerializer.Deserialize<RalliesResponse>(content1, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            // Get page 2
            var response2 = await client.GetAsync($"{BaseUrl}/rallies?page=2&pageSize=5");
            Assert.Equal(HttpStatusCode.OK, response2.StatusCode);
            var content2 = await response2.Content.ReadAsStringAsync();
            var result2 = JsonSerializer.Deserialize<RalliesResponse>(content2, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

            // Verify both pages have items (if total count > pageSize)
            Assert.NotNull(result1);
            Assert.NotNull(result2);

            // If there are enough items for page 2, the items should be different
            if (result1.count > 5)
            {
                Assert.True(result2.items.Count > 0, "Page 2 should have items when total > pageSize");
                // Verify different RowKeys (first item of each page should be different)
                Assert.NotEqual(result1.items[0].RowKey, result2.items[0].RowKey);
            }
        }

        [Fact]
        public async Task RalliesController_Get_CountOnly_ReturnsOnlyCount()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await client.GetAsync($"{BaseUrl}/rallies?countOnly=true");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();

            var result = JsonSerializer.Deserialize<CountResponse>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(result);
            Assert.True(result.count >= 0);
            // Should not have items property
            Assert.DoesNotContain("\"items\"", content);
        }

        [Fact]
        public async Task RalliesController_Get_PaginationStructure_Correct()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await client.GetAsync($"{BaseUrl}/rallies?page=1&pageSize=10");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();

            var result = JsonSerializer.Deserialize<RalliesResponse>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(result);
            Assert.Contains("\"count\"", content);
            Assert.Contains("\"items\"", content);
            Assert.True(result.items.Count <= 10);
        }

        [Fact]
        public async Task RalliesController_Get_WithSearch_PaginationWorks()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            // Search for a common term that should return multiple results
            var response = await client.GetAsync($"{BaseUrl}/rallies?page=1&pageSize=5&q=Rally");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();

            var result = JsonSerializer.Deserialize<RalliesResponse>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(result);
            Assert.Contains("\"count\"", content);
            Assert.Contains("\"items\"", content);
        }

        [Fact]
        public async Task RalliesController_Get_WithFilters_PaginationWorks()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await client.GetAsync($"{BaseUrl}/rallies?page=1&pageSize=5&year=2024");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();

            var result = JsonSerializer.Deserialize<RalliesResponse>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(result);
            Assert.Contains("\"count\"", content);
            Assert.Contains("\"items\"", content);
        }

        [Fact]
        public async Task RalliesController_Get_PageOutOfRange_ReturnsEmptyItems()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            // Request a page far beyond the total count
            var response = await client.GetAsync($"{BaseUrl}/rallies?page=1000&pageSize=5");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var content = await response.Content.ReadAsStringAsync();

            var result = JsonSerializer.Deserialize<RalliesResponse>(content, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            Assert.NotNull(result);
            Assert.Equal(0, result.items.Count);
            Assert.True(result.count >= 0);
        }

        [Fact]
        public async Task RalliesController_Get_ETagHeader_Present()
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            var response = await client.GetAsync($"{BaseUrl}/rallies?page=1&pageSize=20");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.ETag != null, "ETag header should be present for caching");
        }

        [Fact]
        public void RalliesController_Constructor_HasTableFactoryDependency()
        {
            var controllerType = typeof(App_API.Controllers.RalliesController);
            var constructors = controllerType.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);

            var tableFactoryCtor = constructors
                .FirstOrDefault(c => c.GetParameters().Any(p => p.ParameterType == typeof(App_API.Services.TableClientFactory)));

            Assert.NotNull(tableFactoryCtor);
        }

        private class RalliesResponse
        {
            public int count { get; set; }
            public List<RallyItem> items { get; set; } = new();
        }

        private class RallyItem
        {
            public int Year { get; set; }
            public string EventName { get; set; } = "";
            public string RowKey { get; set; } = "";
            public double CompetitiveDistanceKm { get; set; }
            public string DistanceUnit { get; set; } = "";
            public string FormattedDistance { get; set; } = "";
            public string? Country { get; set; }
            public string? Region { get; set; }
            public string? FlagCode { get; set; }
        }

        private class CountResponse
        {
            public int count { get; set; }
        }
    }
}