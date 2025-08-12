using Jindal.Models;
using Jindal.Services.Interfaces;
using Microsoft.Extensions.Logging;
using LocationModel = Jindal.Models.Location;

namespace Jindal.Services
{
    /// <summary>
    /// Hybrid data service that automatically switches between offline and online storage
    /// </summary>
    public class HybridDataService : IDataStore, IDisposable
    {
        private readonly ILocalDataStore _localStore;
        private readonly IApiDataStore _apiStore;
        private readonly ConnectivityService _connectivityService;
        private readonly ILogger<HybridDataService>? _logger;
        
        private bool _isDisposed = false;
        private bool _preferOfflineMode = false;
        
        public HybridDataService(
            ILocalDataStore localStore,
            IApiDataStore apiStore,
            ConnectivityService connectivityService,
            ILogger<HybridDataService>? logger = null)
        {
            _localStore = localStore ?? throw new ArgumentNullException(nameof(localStore));
            _apiStore = apiStore ?? throw new ArgumentNullException(nameof(apiStore));
            _connectivityService = connectivityService ?? throw new ArgumentNullException(nameof(connectivityService));
            _logger = logger;

            // Always ensure local store is initialized
            _ = InitializeAsync();
        }

        private async Task InitializeAsync()
        {
            try
            {
                await _localStore.InitializeAsync();
                _logger?.LogInformation("HybridDataService initialized");
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to initialize HybridDataService");
            }
        }

        /// <summary>
        /// Determines the best data store to use based on connectivity and preferences
        /// </summary>
        private async Task<IDataStore> GetBestDataStoreAsync(bool forWrite = false)
        {
            // Always use local store for writes when offline
            var isOnline = await _connectivityService.IsConnectedAsync();
            
            if (!isOnline || _preferOfflineMode)
            {
                _logger?.LogDebug("Using local store (offline: {IsOffline}, prefer offline: {PreferOffline})", 
                    !isOnline, _preferOfflineMode);
                return _localStore;
            }

            // For online scenarios, check API availability
            var isApiAvailable = await _apiStore.IsAvailableAsync();
            if (isApiAvailable)
            {
                _logger?.LogDebug("Using API store (online and API available)");
                return _apiStore;
            }

            _logger?.LogDebug("Using local store (API unavailable)");
            return _localStore;
        }

        /// <summary>
        /// Gets data with fallback strategy: try online first, fall back to local
        /// </summary>
        private async Task<T> GetDataWithFallbackAsync<T>(
            Func<IDataStore, Task<T>> getFromStore,
            T fallbackValue)
        {
            try
            {
                var primaryStore = await GetBestDataStoreAsync(false);
                var result = await getFromStore(primaryStore);
                
                // If result is empty and we used API, try local as fallback
                if (IsEmptyResult(result) && primaryStore == _apiStore)
                {
                    _logger?.LogDebug("API returned empty result, trying local store");
                    result = await getFromStore(_localStore);
                }
                
                return result;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Primary store failed, trying fallback");
                try
                {
                    return await getFromStore(_localStore);
                }
                catch (Exception fallbackEx)
                {
                    _logger?.LogError(fallbackEx, "Both primary and fallback stores failed");
                    return fallbackValue;
                }
            }
        }

        /// <summary>
        /// Performs write operations with sync queue when offline
        /// </summary>
        private async Task<bool> PerformWriteOperationAsync<T>(
            Func<IDataStore, Task<bool>> operation,
            string operationType,
            string entityType,
            T? entity = null,
            int? entityId = null) where T : class
        {
            try
            {
                var store = await GetBestDataStoreAsync(true);
                var success = await operation(store);
                
                // If using local store and the operation succeeded, 
                // the sync operation was already queued in LocalSqliteDataStore
                if (success && store == _localStore)
                {
                    _logger?.LogDebug("Write operation queued for sync: {Operation} {EntityType}", operationType, entityType);
                }
                
                return success;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Write operation failed: {Operation} {EntityType}", operationType, entityType);
                return false;
            }
        }

        private static bool IsEmptyResult<T>(T result)
        {
            return result switch
            {
                null => true,
                System.Collections.ICollection collection => collection.Count == 0,
                string str => string.IsNullOrEmpty(str),
                _ => false
            };
        }

        #region IDataStore Implementation

        public async Task<bool> IsAvailableAsync()
        {
            // Hybrid service is always available if at least local store is available
            return await _localStore.IsAvailableAsync();
        }

        public async Task<bool> TestConnectionAsync()
        {
            var localAvailable = await _localStore.TestConnectionAsync();
            var apiAvailable = await _apiStore.TestConnectionAsync();
            
            _logger?.LogDebug("Connection test: Local={LocalAvailable}, API={ApiAvailable}", localAvailable, apiAvailable);
            
            return localAvailable; // At minimum, local should be available
        }

        public string GetConnectionInfo()
        {
            return $"Hybrid: Local={_localStore.GetConnectionInfo()}, API={_apiStore.GetConnectionInfo()}";
        }

        // Users
        public async Task<User?> AuthenticateUserAsync(string username, string password)
        {
            return await GetDataWithFallbackAsync(
                store => store.AuthenticateUserAsync(username, password),
                null);
        }

        public async Task<List<User>> GetUsersAsync()
        {
            return await GetDataWithFallbackAsync(
                store => store.GetUsersAsync(),
                new List<User>());
        }

        public async Task<User?> GetUserByIdAsync(int id)
        {
            return await GetDataWithFallbackAsync(
                store => store.GetUserByIdAsync(id),
                null);
        }

        public async Task<bool> CreateUserAsync(User user)
        {
            return await PerformWriteOperationAsync(
                store => store.CreateUserAsync(user),
                "Create", "User", user);
        }

        public async Task<bool> UpdateUserAsync(User user)
        {
            return await PerformWriteOperationAsync(
                store => store.UpdateUserAsync(user),
                "Update", "User", user, user.Id);
        }

        public async Task<bool> DeleteUserAsync(int userId)
        {
            return await PerformWriteOperationAsync(
                store => store.DeleteUserAsync(userId),
                "Delete", "User", entityId: userId);
        }

        // Rooms
        public async Task<List<Room>> GetRoomsAsync()
        {
            return await GetDataWithFallbackAsync(
                store => store.GetRoomsAsync(),
                new List<Room>());
        }

        public async Task<List<Room>> GetAvailableRoomsAsync()
        {
            return await GetDataWithFallbackAsync(
                store => store.GetAvailableRoomsAsync(),
                new List<Room>());
        }

        public async Task<bool> CreateRoomAsync(Room room)
        {
            return await PerformWriteOperationAsync(
                store => store.CreateRoomAsync(room),
                "Create", "Room", room);
        }

        public async Task<bool> UpdateRoomAsync(Room room)
        {
            return await PerformWriteOperationAsync(
                store => store.UpdateRoomAsync(room),
                "Update", "Room", room, room.Id);
        }

        public async Task<bool> DeleteRoomAsync(int roomId)
        {
            return await PerformWriteOperationAsync(
                store => store.DeleteRoomAsync(roomId),
                "Delete", "Room", entityId: roomId);
        }

        // Locations
        public async Task<List<LocationModel>> GetLocationsAsync()
        {
            return await GetDataWithFallbackAsync(
                store => store.GetLocationsAsync(),
                new List<LocationModel>());
        }

        public async Task<bool> CreateLocationAsync(LocationModel location)
        {
            return await PerformWriteOperationAsync(
                store => store.CreateLocationAsync(location),
                "Create", "Location", location);
        }

        public async Task<bool> UpdateLocationAsync(LocationModel location)
        {
            return await PerformWriteOperationAsync(
                store => store.UpdateLocationAsync(location),
                "Update", "Location", location, location.Id);
        }

        public async Task<bool> DeleteLocationAsync(int locationId)
        {
            return await PerformWriteOperationAsync(
                store => store.DeleteLocationAsync(locationId),
                "Delete", "Location", entityId: locationId);
        }

        // CheckInOut
        public async Task<List<CheckInOut>> GetCheckInOutsAsync()
        {
            return await GetDataWithFallbackAsync(
                store => store.GetCheckInOutsAsync(),
                new List<CheckInOut>());
        }

        public async Task<List<CheckInOut>> GetActiveGuestsAsync()
        {
            return await GetDataWithFallbackAsync(
                store => store.GetActiveGuestsAsync(),
                new List<CheckInOut>());
        }

        public async Task<CheckInOut?> GetCheckInOutByIdAsync(int id)
        {
            return await GetDataWithFallbackAsync(
                store => store.GetCheckInOutByIdAsync(id),
                null);
        }

        public async Task<bool> CreateCheckInOutAsync(CheckInOut checkInOut)
        {
            return await PerformWriteOperationAsync(
                store => store.CreateCheckInOutAsync(checkInOut),
                "Create", "CheckInOut", checkInOut);
        }

        public async Task<bool> UpdateCheckInOutAsync(CheckInOut checkInOut)
        {
            return await PerformWriteOperationAsync(
                store => store.UpdateCheckInOutAsync(checkInOut),
                "Update", "CheckInOut", checkInOut, checkInOut.Id);
        }

        public async Task<bool> DeleteCheckInOutAsync(int checkInOutId)
        {
            return await PerformWriteOperationAsync(
                store => store.DeleteCheckInOutAsync(checkInOutId),
                "Delete", "CheckInOut", entityId: checkInOutId);
        }

        #endregion

        #region Additional Methods

        /// <summary>
        /// Forces the service to prefer offline mode
        /// </summary>
        public void SetPreferOfflineMode(bool preferOffline)
        {
            _preferOfflineMode = preferOffline;
            _logger?.LogInformation("Prefer offline mode set to: {PreferOffline}", preferOffline);
        }

        /// <summary>
        /// Gets the current operational mode
        /// </summary>
        public async Task<string> GetOperationalModeAsync()
        {
            var isOnline = await _connectivityService.IsConnectedAsync();
            var isApiAvailable = isOnline && await _apiStore.IsAvailableAsync();
            
            return (isOnline, isApiAvailable, _preferOfflineMode) switch
            {
                (false, _, _) => "Offline (No Connectivity)",
                (true, false, _) => "Offline (API Unavailable)",
                (true, true, true) => "Offline (Preferred)",
                (true, true, false) => "Online",
                _ => "Unknown"
            };
        }

        /// <summary>
        /// Gets statistics about both stores
        /// </summary>
        public async Task<Dictionary<string, object>> GetStoreStatisticsAsync()
        {
            var stats = new Dictionary<string, object>();
            
            try
            {
                var localEntityCounts = await _localStore.GetEntityCountsAsync();
                var localDbSize = await _localStore.GetDatabaseSizeAsync();
                var pendingSync = await _localStore.GetPendingSyncCountAsync();
                var isOnline = await _connectivityService.IsConnectedAsync();
                var isApiAvailable = isOnline && await _apiStore.IsAvailableAsync();
                
                stats["LocalDatabase"] = new Dictionary<string, object>
                {
                    ["EntityCounts"] = localEntityCounts,
                    ["DatabaseSize"] = localDbSize,
                    ["PendingSync"] = pendingSync
                };
                
                stats["Connectivity"] = new Dictionary<string, object>
                {
                    ["IsOnline"] = isOnline,
                    ["IsApiAvailable"] = isApiAvailable,
                    ["PreferOfflineMode"] = _preferOfflineMode,
                    ["OperationalMode"] = await GetOperationalModeAsync()
                };
                
                if (isApiAvailable)
                {
                    // Could add API-specific stats here
                    stats["API"] = new Dictionary<string, object>
                    {
                        ["Available"] = true,
                        ["BaseUrl"] = _apiStore.GetConnectionInfo()
                    };
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error getting store statistics");
                stats["Error"] = ex.Message;
            }
            
            return stats;
        }

        #endregion

        #region IDisposable

        public void Dispose()
        {
            if (!_isDisposed)
            {
                _localStore?.Dispose();
                _apiStore?.Dispose();
                _isDisposed = true;
            }
        }

        #endregion
    }
}
