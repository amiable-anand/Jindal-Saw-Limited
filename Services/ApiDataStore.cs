using Jindal.Models;
using Jindal.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Polly;
using Polly.Extensions.Http;
using System.Net.Http.Json;
using System.Text.Json;
using LocationModel = Jindal.Models.Location;

namespace Jindal.Services
{
    /// <summary>
    /// API-based data store with retry policies and conflict resolution
    /// </summary>
    public class ApiDataStore : IApiDataStore, IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly ILogger<ApiDataStore>? _logger;
        private readonly string _baseUrl;
        private readonly IAsyncPolicy<HttpResponseMessage> _retryPolicy;
        private string? _authToken;
        private DateTime? _tokenExpiry;
        private bool _disposed = false;

        public ApiDataStore(HttpClient httpClient, IConfiguration? configuration = null, ILogger<ApiDataStore>? logger = null)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _logger = logger;

            // Get base URL from configuration
            _baseUrl = configuration?["ApiSettings:BaseUrl"] ?? "http://localhost:5177/api/";
            if (!_baseUrl.EndsWith("/"))
                _baseUrl += "/";

            // Configure HttpClient
            _httpClient.Timeout = TimeSpan.FromSeconds(30);
            _httpClient.DefaultRequestHeaders.Clear();
            _httpClient.DefaultRequestHeaders.Add("Accept", "application/json");
            _httpClient.DefaultRequestHeaders.Add("User-Agent", "JindalGuestManagement/2.0.0");

            // Create retry policy with exponential backoff
            _retryPolicy = Policy
                .HandleResult<HttpResponseMessage>(r => !r.IsSuccessStatusCode)
                .Or<HttpRequestException>()
                .Or<TaskCanceledException>()
                .WaitAndRetryAsync(
                    retryCount: 3,
                    sleepDurationProvider: retryAttempt => TimeSpan.FromSeconds(Math.Pow(2, retryAttempt)),
                    onRetry: (outcome, timespan, retryCount, context) =>
                    {
                        _logger?.LogWarning("Retry {RetryCount} for {Url} after {Delay}ms", 
                            retryCount, context.GetValueOrDefault("url"), timespan.TotalMilliseconds);
                    });
        }

        #region Authentication

        public async Task<bool> LoginAsync(string username, string password)
        {
            try
            {
                var loginRequest = new { Username = username, Password = password };
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.PostAsJsonAsync($"{_baseUrl}Users/authenticate", loginRequest);
                }, "login");

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync();
                    var loginResponse = JsonSerializer.Deserialize<LoginResponse>(content, JsonOptions);

                    if (loginResponse?.Token != null)
                    {
                        _authToken = loginResponse.Token;
                        _tokenExpiry = loginResponse.ExpiresAt;
                        SetAuthHeader();
                        _logger?.LogInformation("Successfully authenticated as {Username}", username);
                        return true;
                    }
                }

                _logger?.LogWarning("Login failed for {Username}", username);
                return false;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error during login for {Username}", username);
                return false;
            }
        }

        public async Task LogoutAsync()
        {
            _authToken = null;
            _tokenExpiry = null;
            _httpClient.DefaultRequestHeaders.Authorization = null;
            _logger?.LogInformation("User logged out");
        }

        public async Task<bool> IsAuthenticatedAsync()
        {
            return !string.IsNullOrEmpty(_authToken) && 
                   (_tokenExpiry == null || _tokenExpiry > DateTime.UtcNow);
        }

        private void SetAuthHeader()
        {
            if (!string.IsNullOrEmpty(_authToken))
            {
                _httpClient.DefaultRequestHeaders.Authorization = 
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _authToken);
            }
        }

        #endregion

        #region IDataStore Implementation

        public async Task<bool> IsAvailableAsync()
        {
            try
            {
                var response = await _httpClient.GetAsync($"{_baseUrl.TrimEnd('/')}/health".Replace("/api/health", "/health"));
                return response.IsSuccessStatusCode;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> TestConnectionAsync()
        {
            return await IsAvailableAsync();
        }

        public string GetConnectionInfo()
        {
            return $"API: {_baseUrl}";
        }

        // Users
        public async Task<User?> AuthenticateUserAsync(string username, string password)
        {
            var success = await LoginAsync(username, password);
            if (success)
            {
                var users = await GetUsersAsync();
                return users.FirstOrDefault(u => u.Username == username);
            }
            return null;
        }

        public async Task<List<User>> GetUsersAsync()
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.GetAsync($"{_baseUrl}Users");
                }, "get-users");

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync();
                    return JsonSerializer.Deserialize<List<User>>(content, JsonOptions) ?? new List<User>();
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error getting users from API");
            }
            return new List<User>();
        }

        public async Task<User?> GetUserByIdAsync(int id)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.GetAsync($"{_baseUrl}Users/{id}");
                }, $"get-user-{id}");

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync();
                    return JsonSerializer.Deserialize<User>(content, JsonOptions);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error getting user {UserId} from API", id);
            }
            return null;
        }

        public async Task<bool> CreateUserAsync(User user)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.PostAsJsonAsync($"{_baseUrl}Users", user, JsonOptions);
                }, "create-user");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error creating user via API");
                return false;
            }
        }

        public async Task<bool> UpdateUserAsync(User user)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.PutAsJsonAsync($"{_baseUrl}Users/{user.Id}", user, JsonOptions);
                }, $"update-user-{user.Id}");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error updating user via API");
                return false;
            }
        }

        public async Task<bool> DeleteUserAsync(int userId)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.DeleteAsync($"{_baseUrl}Users/{userId}");
                }, $"delete-user-{userId}");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error deleting user via API");
                return false;
            }
        }

        // Rooms
        public async Task<List<Room>> GetRoomsAsync()
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.GetAsync($"{_baseUrl}Rooms");
                }, "get-rooms");

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync();
                    return JsonSerializer.Deserialize<List<Room>>(content, JsonOptions) ?? new List<Room>();
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error getting rooms from API");
            }
            return new List<Room>();
        }

        public async Task<List<Room>> GetAvailableRoomsAsync()
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.GetAsync($"{_baseUrl}Rooms/available");
                }, "get-available-rooms");

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync();
                    return JsonSerializer.Deserialize<List<Room>>(content, JsonOptions) ?? new List<Room>();
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error getting available rooms from API");
            }
            return new List<Room>();
        }

        public async Task<bool> CreateRoomAsync(Room room)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.PostAsJsonAsync($"{_baseUrl}Rooms", room, JsonOptions);
                }, "create-room");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error creating room via API");
                return false;
            }
        }

        public async Task<bool> UpdateRoomAsync(Room room)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.PutAsJsonAsync($"{_baseUrl}Rooms/{room.Id}", room, JsonOptions);
                }, $"update-room-{room.Id}");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error updating room via API");
                return false;
            }
        }

        public async Task<bool> DeleteRoomAsync(int roomId)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.DeleteAsync($"{_baseUrl}Rooms/{roomId}");
                }, $"delete-room-{roomId}");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error deleting room via API");
                return false;
            }
        }

        // Locations
        public async Task<List<LocationModel>> GetLocationsAsync()
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.GetAsync($"{_baseUrl}Locations");
                }, "get-locations");

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync();
                    return JsonSerializer.Deserialize<List<LocationModel>>(content, JsonOptions) ?? new List<LocationModel>();
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error getting locations from API");
            }
            return new List<LocationModel>();
        }

        public async Task<bool> CreateLocationAsync(LocationModel location)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.PostAsJsonAsync($"{_baseUrl}Locations", location, JsonOptions);
                }, "create-location");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error creating location via API");
                return false;
            }
        }

        public async Task<bool> UpdateLocationAsync(LocationModel location)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.PutAsJsonAsync($"{_baseUrl}Locations/{location.Id}", location, JsonOptions);
                }, $"update-location-{location.Id}");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error updating location via API");
                return false;
            }
        }

        public async Task<bool> DeleteLocationAsync(int locationId)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.DeleteAsync($"{_baseUrl}Locations/{locationId}");
                }, $"delete-location-{locationId}");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error deleting location via API");
                return false;
            }
        }

        // CheckInOut
        public async Task<List<CheckInOut>> GetCheckInOutsAsync()
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.GetAsync($"{_baseUrl}CheckInOut");
                }, "get-checkinouts");

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync();
                    return JsonSerializer.Deserialize<List<CheckInOut>>(content, JsonOptions) ?? new List<CheckInOut>();
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error getting check-in/outs from API");
            }
            return new List<CheckInOut>();
        }

        public async Task<List<CheckInOut>> GetActiveGuestsAsync()
        {
            // For API, we'll filter active guests on the client side
            var allCheckInOuts = await GetCheckInOutsAsync();
            return allCheckInOuts.Where(c => c.CheckOutDate == null && c.CheckOutTime == null).ToList();
        }

        public async Task<CheckInOut?> GetCheckInOutByIdAsync(int id)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.GetAsync($"{_baseUrl}CheckInOut/{id}");
                }, $"get-checkinout-{id}");

                if (response.IsSuccessStatusCode)
                {
                    var content = await response.Content.ReadAsStringAsync();
                    return JsonSerializer.Deserialize<CheckInOut>(content, JsonOptions);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error getting check-in/out {CheckInOutId} from API", id);
            }
            return null;
        }

        public async Task<bool> CreateCheckInOutAsync(CheckInOut checkInOut)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.PostAsJsonAsync($"{_baseUrl}CheckInOut", checkInOut, JsonOptions);
                }, "create-checkinout");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error creating check-in/out via API");
                return false;
            }
        }

        public async Task<bool> UpdateCheckInOutAsync(CheckInOut checkInOut)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.PutAsJsonAsync($"{_baseUrl}CheckInOut/{checkInOut.Id}", checkInOut, JsonOptions);
                }, $"update-checkinout-{checkInOut.Id}");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error updating check-in/out via API");
                return false;
            }
        }

        public async Task<bool> DeleteCheckInOutAsync(int checkInOutId)
        {
            try
            {
                var response = await ExecuteWithRetryAsync(async () =>
                {
                    return await _httpClient.DeleteAsync($"{_baseUrl}CheckInOut/{checkInOutId}");
                }, $"delete-checkinout-{checkInOutId}");

                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error deleting check-in/out via API");
                return false;
            }
        }

        #endregion

        #region IApiDataStore Extended Methods

        public async Task<List<T>> GetUpdatedEntitiesAsync<T>(DateTime since) where T : class
        {
            // This would require API endpoint modifications to support timestamp filtering
            // For now, return empty list - would need to implement incremental sync on API side
            _logger?.LogWarning("GetUpdatedEntitiesAsync not yet implemented for type {Type}", typeof(T).Name);
            return new List<T>();
        }

        public async Task<bool> BatchCreateAsync<T>(List<T> entities) where T : class
        {
            // Process entities one by one for now - could be optimized with batch API endpoints
            var successCount = 0;
            foreach (var entity in entities)
            {
                try
                {
                    var success = entity switch
                    {
                        User user => await CreateUserAsync(user),
                        Room room => await CreateRoomAsync(room),
                        LocationModel location => await CreateLocationAsync(location),
                        CheckInOut checkInOut => await CreateCheckInOutAsync(checkInOut),
                        _ => false
                    };
                    if (success) successCount++;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Error in batch create for entity type {Type}", typeof(T).Name);
                }
            }
            return successCount == entities.Count;
        }

        public async Task<bool> BatchUpdateAsync<T>(List<T> entities) where T : class
        {
            var successCount = 0;
            foreach (var entity in entities)
            {
                try
                {
                    var success = entity switch
                    {
                        User user => await UpdateUserAsync(user),
                        Room room => await UpdateRoomAsync(room),
                        LocationModel location => await UpdateLocationAsync(location),
                        CheckInOut checkInOut => await UpdateCheckInOutAsync(checkInOut),
                        _ => false
                    };
                    if (success) successCount++;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Error in batch update for entity type {Type}", typeof(T).Name);
                }
            }
            return successCount == entities.Count;
        }

        public async Task<bool> BatchDeleteAsync<T>(List<int> ids) where T : class
        {
            var successCount = 0;
            foreach (var id in ids)
            {
                try
                {
                    var success = typeof(T).Name switch
                    {
                        nameof(User) => await DeleteUserAsync(id),
                        nameof(Room) => await DeleteRoomAsync(id),
                        nameof(LocationModel) => await DeleteLocationAsync(id),
                        nameof(CheckInOut) => await DeleteCheckInOutAsync(id),
                        _ => false
                    };
                    if (success) successCount++;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Error in batch delete for entity type {Type}, ID {Id}", typeof(T).Name, id);
                }
            }
            return successCount == ids.Count;
        }

        public async Task<T?> GetLatestVersionAsync<T>(int id) where T : class
        {
            // Get the latest version from the server for conflict resolution
            return typeof(T).Name switch
            {
                nameof(User) => await GetUserByIdAsync(id) as T,
                nameof(Room) => (await GetRoomsAsync()).FirstOrDefault(r => r.Id == id) as T,
                nameof(LocationModel) => (await GetLocationsAsync()).FirstOrDefault(l => l.Id == id) as T,
                nameof(CheckInOut) => await GetCheckInOutByIdAsync(id) as T,
                _ => null
            };
        }

        public async Task<bool> ResolveConflictAsync<T>(int id, T localVersion, T serverVersion, string resolution) where T : class
        {
            // Implement conflict resolution strategy
            switch (resolution.ToLowerInvariant())
            {
                case "serverwins":
                    // Server version is already authoritative, no action needed
                    return true;

                case "clientwins":
                    // Update server with local version
                    return localVersion switch
                    {
                        User user => await UpdateUserAsync(user),
                        Room room => await UpdateRoomAsync(room),
                        LocationModel location => await UpdateLocationAsync(location),
                        CheckInOut checkInOut => await UpdateCheckInOutAsync(checkInOut),
                        _ => false
                    };

                case "merge":
                    // For now, implement simple merge - could be enhanced with more sophisticated logic
                    _logger?.LogWarning("Merge conflict resolution not fully implemented for {Type}", typeof(T).Name);
                    return false;

                default:
                    _logger?.LogError("Unknown conflict resolution strategy: {Resolution}", resolution);
                    return false;
            }
        }

        #endregion

        #region Private Methods

        private async Task<HttpResponseMessage> ExecuteWithRetryAsync(Func<Task<HttpResponseMessage>> operation, string operationName)
        {
            var context = new Context(operationName);
            context["url"] = operationName;
            return await _retryPolicy.ExecuteAsync(operation, context);
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        #endregion

        #region IDisposable

        public void Dispose()
        {
            if (!_disposed)
            {
                _httpClient?.Dispose();
                _disposed = true;
            }
        }

        #endregion
    }

    // Helper classes for API responses
    public class LoginResponse
    {
        public string Token { get; set; } = string.Empty;
        public DateTime ExpiresAt { get; set; }
        public ApiUser? User { get; set; }
    }

    public class ApiUser
    {
        public int Id { get; set; }
        public string Username { get; set; } = string.Empty;
        public string FullName { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public UserRole Role { get; set; }
        public int Permissions { get; set; }
        public bool IsActive { get; set; }
    }
}
