using Jindal.Models;
using LocationModel = Jindal.Models.Location;

namespace Jindal.Services.Interfaces
{
    /// <summary>
    /// Abstract data store interface for offline/online storage abstraction
    /// </summary>
    public interface IDataStore
    {
        // Connection and health
        Task<bool> IsAvailableAsync();
        Task<bool> TestConnectionAsync();
        string GetConnectionInfo();

        // Users
        Task<User?> AuthenticateUserAsync(string username, string password);
        Task<List<User>> GetUsersAsync();
        Task<User?> GetUserByIdAsync(int id);
        Task<bool> CreateUserAsync(User user);
        Task<bool> UpdateUserAsync(User user);
        Task<bool> DeleteUserAsync(int userId);

        // Rooms
        Task<List<Room>> GetRoomsAsync();
        Task<List<Room>> GetAvailableRoomsAsync();
        Task<bool> CreateRoomAsync(Room room);
        Task<bool> UpdateRoomAsync(Room room);
        Task<bool> DeleteRoomAsync(int roomId);

        // Locations
        Task<List<LocationModel>> GetLocationsAsync();
        Task<bool> CreateLocationAsync(LocationModel location);
        Task<bool> UpdateLocationAsync(LocationModel location);
        Task<bool> DeleteLocationAsync(int locationId);

        // CheckInOut
        Task<List<CheckInOut>> GetCheckInOutsAsync();
        Task<List<CheckInOut>> GetActiveGuestsAsync();
        Task<CheckInOut?> GetCheckInOutByIdAsync(int id);
        Task<bool> CreateCheckInOutAsync(CheckInOut checkInOut);
        Task<bool> UpdateCheckInOutAsync(CheckInOut checkInOut);
        Task<bool> DeleteCheckInOutAsync(int checkInOutId);
    }

    /// <summary>
    /// Extended interface for local SQLite store with sync capabilities
    /// </summary>
    public interface ILocalDataStore : IDataStore
    {
        // Sync operations
        Task<List<SyncOperation>> GetPendingSyncOperationsAsync();
        Task<bool> AddSyncOperationAsync(SyncOperation operation);
        Task<bool> UpdateSyncOperationAsync(SyncOperation operation);
        Task<bool> DeleteSyncOperationAsync(int operationId);
        Task<int> GetPendingSyncCountAsync();
        Task ClearSyncedOperationsAsync(TimeSpan olderThan);

        // Offline-specific operations
        Task InitializeAsync();
        Task<long> GetDatabaseSizeAsync();
        Task<Dictionary<string, int>> GetEntityCountsAsync();
    }

    /// <summary>
    /// Extended interface for API-based remote store
    /// </summary>
    public interface IApiDataStore : IDataStore
    {
        // Authentication
        Task<bool> LoginAsync(string username, string password);
        Task LogoutAsync();
        Task<bool> IsAuthenticatedAsync();

        // Batch operations for sync
        Task<List<T>> GetUpdatedEntitiesAsync<T>(DateTime since) where T : class;
        Task<bool> BatchCreateAsync<T>(List<T> entities) where T : class;
        Task<bool> BatchUpdateAsync<T>(List<T> entities) where T : class;
        Task<bool> BatchDeleteAsync<T>(List<int> ids) where T : class;

        // Conflict resolution
        Task<T?> GetLatestVersionAsync<T>(int id) where T : class;
        Task<bool> ResolveConflictAsync<T>(int id, T localVersion, T serverVersion, string resolution) where T : class;
    }
}
