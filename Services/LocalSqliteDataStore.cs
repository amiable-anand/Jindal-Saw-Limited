using SQLite;
using Jindal.Models;
using Jindal.Services.Interfaces;
using Microsoft.Extensions.Logging;
using LocationModel = Jindal.Models.Location;

namespace Jindal.Services
{
    /// <summary>
    /// SQLite-based local data store with sync operation tracking
    /// </summary>
    public class LocalSqliteDataStore : ILocalDataStore, IDisposable
    {
        private readonly ILogger<LocalSqliteDataStore>? _logger;
        private readonly string _databasePath;
        private SQLiteAsyncConnection? _database;
        private readonly SemaphoreSlim _semaphore = new(1, 1);
        private bool _disposed = false;

        public LocalSqliteDataStore(ILogger<LocalSqliteDataStore>? logger = null)
        {
            _logger = logger;
            _databasePath = Path.Combine(FileSystem.AppDataDirectory, "JindalGuesthouse.db3");
        }

        public async Task InitializeAsync()
        {
            await _semaphore.WaitAsync();
            try
            {
                if (_database != null)
                    return;

                _database = new SQLiteAsyncConnection(_databasePath);

                // Create all tables
                await _database.CreateTableAsync<User>();
                await _database.CreateTableAsync<Room>();
                await _database.CreateTableAsync<LocationModel>();
                await _database.CreateTableAsync<CheckInOut>();
                await _database.CreateTableAsync<SyncOperation>();

                // Create indexes for performance
                await CreateIndexesAsync();

                // Ensure default data
                await EnsureDefaultDataAsync();

                _logger?.LogInformation("Local SQLite database initialized at: {DatabasePath}", _databasePath);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to initialize local SQLite database");
                throw;
            }
            finally
            {
                _semaphore.Release();
            }
        }

        private async Task CreateIndexesAsync()
        {
            var indexCommands = new[]
            {
                "CREATE INDEX IF NOT EXISTS idx_sync_operations_status ON SyncOperation(Status)",
                "CREATE INDEX IF NOT EXISTS idx_sync_operations_created ON SyncOperation(CreatedAt)",
                "CREATE INDEX IF NOT EXISTS idx_sync_operations_entity ON SyncOperation(EntityType, EntityId)",
                "CREATE INDEX IF NOT EXISTS idx_checkinout_room ON CheckInOut(RoomNumber)",
                "CREATE INDEX IF NOT EXISTS idx_checkinout_checkout ON CheckInOut(CheckOutDate, CheckOutTime)",
                "CREATE INDEX IF NOT EXISTS idx_rooms_availability ON Room(Availability)",
                "CREATE INDEX IF NOT EXISTS idx_users_username ON User(Username)"
            };

            foreach (var cmd in indexCommands)
            {
                try
                {
                    await _database!.ExecuteAsync(cmd);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "Failed to create index: {Command}", cmd);
                }
            }
        }

        private async Task EnsureDefaultDataAsync()
        {
            // Ensure default locations
            var locationCount = await _database!.Table<LocationModel>().CountAsync();
            if (locationCount == 0)
            {
                var defaultLocations = new[]
                {
                    new LocationModel { Name = "Main Building", LocationCode = "MB", Address = "123 Main St" },
                    new LocationModel { Name = "Guest House", LocationCode = "GH", Address = "456 Guest Ave" },
                    new LocationModel { Name = "Conference Center", LocationCode = "CC", Address = "789 Conference Blvd" }
                };
                await _database.InsertAllAsync(defaultLocations);
                _logger?.LogInformation("Created {Count} default locations", defaultLocations.Length);
            }

            // Ensure default rooms
            var roomCount = await _database.Table<Room>().CountAsync();
            if (roomCount == 0)
            {
                var locations = await _database.Table<LocationModel>().ToListAsync();
                if (locations.Any())
                {
                    var mainBuildingId = locations.First().Id;
                    var defaultRooms = new[]
                    {
                        new Room { RoomNumber = 101, Availability = "Available", LocationId = mainBuildingId, Remark = "Standard room" },
                        new Room { RoomNumber = 102, Availability = "Available", LocationId = mainBuildingId, Remark = "Standard room" },
                        new Room { RoomNumber = 103, Availability = "Available", LocationId = mainBuildingId, Remark = "Deluxe room" },
                        new Room { RoomNumber = 201, Availability = "Available", LocationId = mainBuildingId, Remark = "Conference room" },
                        new Room { RoomNumber = 202, Availability = "Available", LocationId = mainBuildingId, Remark = "Meeting room" }
                    };
                    await _database.InsertAllAsync(defaultRooms);
                    _logger?.LogInformation("Created {Count} default rooms", defaultRooms.Length);
                }
            }

            // Ensure default admin user
            var adminUser = await _database.Table<User>()
                .Where(u => u.Role == UserRole.Admin)
                .FirstOrDefaultAsync();

            if (adminUser == null)
            {
                var defaultAdmin = new User
                {
                    Username = "admin",
                    Password = BCrypt.Net.BCrypt.HashPassword("JindalAdmin2024!@#"),
                    Role = UserRole.Admin,
                    FullName = "System Administrator",
                    Email = "admin@jindal.com",
                    Permissions = (int)Permission.All,
                    IsActive = true
                };
                await _database.InsertAsync(defaultAdmin);
                _logger?.LogInformation("Created default admin user");
            }
        }

        #region IDataStore Implementation

        public async Task<bool> IsAvailableAsync()
        {
            await InitializeAsync();
            return _database != null;
        }

        public async Task<bool> TestConnectionAsync()
        {
            try
            {
                await InitializeAsync();
                await _database!.Table<User>().CountAsync();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public string GetConnectionInfo()
        {
            return $"SQLite: {_databasePath}";
        }

        // Users
        public async Task<User?> AuthenticateUserAsync(string username, string password)
        {
            await InitializeAsync();
            try
            {
                var user = await _database!.Table<User>()
                    .Where(u => u.Username == username && u.IsActive)
                    .FirstOrDefaultAsync();

                if (user != null && BCrypt.Net.BCrypt.Verify(password, user.Password))
                {
                    user.LastLoginAt = DateTime.Now;
                    await _database.UpdateAsync(user);
                    return user;
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Authentication error for user: {Username}", username);
            }
            return null;
        }

        public async Task<List<User>> GetUsersAsync()
        {
            await InitializeAsync();
            return await _database!.Table<User>().ToListAsync();
        }

        public async Task<User?> GetUserByIdAsync(int id)
        {
            await InitializeAsync();
            return await _database!.Table<User>().Where(u => u.Id == id).FirstOrDefaultAsync();
        }

        public async Task<bool> CreateUserAsync(User user)
        {
            await InitializeAsync();
            try
            {
                user.Password = BCrypt.Net.BCrypt.HashPassword(user.Password);
                await _database!.InsertAsync(user);

                // Add sync operation
                await AddCreateSyncOperation("User", user);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error creating user: {Username}", user.Username);
                return false;
            }
        }

        public async Task<bool> UpdateUserAsync(User user)
        {
            await InitializeAsync();
            try
            {
                await _database!.UpdateAsync(user);

                // Add sync operation
                await AddUpdateSyncOperation("User", user.Id, user);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error updating user: {UserId}", user.Id);
                return false;
            }
        }

        public async Task<bool> DeleteUserAsync(int userId)
        {
            await InitializeAsync();
            try
            {
                var user = await GetUserByIdAsync(userId);
                if (user != null)
                {
                    await _database!.DeleteAsync(user);

                    // Add sync operation
                    await AddDeleteSyncOperation("User", userId);
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error deleting user: {UserId}", userId);
                return false;
            }
        }

        // Rooms
        public async Task<List<Room>> GetRoomsAsync()
        {
            await InitializeAsync();
            var rooms = await _database!.Table<Room>().ToListAsync();
            var locations = await GetLocationsAsync();

            foreach (var room in rooms)
            {
                room.LocationName = locations.FirstOrDefault(l => l.Id == room.LocationId)?.Name ?? "";
            }

            return rooms;
        }

        public async Task<List<Room>> GetAvailableRoomsAsync()
        {
            await InitializeAsync();
            var allRooms = await GetRoomsAsync();
            var activeGuests = await GetActiveGuestsAsync();

            var occupiedRoomNumbers = activeGuests
                .Where(g => g.RoomNumber > 0)
                .Select(g => g.RoomNumber)
                .ToHashSet();

            return allRooms.Where(r => !occupiedRoomNumbers.Contains(r.RoomNumber)).ToList();
        }

        public async Task<bool> CreateRoomAsync(Room room)
        {
            await InitializeAsync();
            try
            {
                await _database!.InsertAsync(room);
                await AddCreateSyncOperation("Room", room);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error creating room: {RoomNumber}", room.RoomNumber);
                return false;
            }
        }

        public async Task<bool> UpdateRoomAsync(Room room)
        {
            await InitializeAsync();
            try
            {
                await _database!.UpdateAsync(room);
                await AddUpdateSyncOperation("Room", room.Id, room);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error updating room: {RoomId}", room.Id);
                return false;
            }
        }

        public async Task<bool> DeleteRoomAsync(int roomId)
        {
            await InitializeAsync();
            try
            {
                var room = await _database!.Table<Room>().Where(r => r.Id == roomId).FirstOrDefaultAsync();
                if (room != null)
                {
                    await _database.DeleteAsync(room);
                    await AddDeleteSyncOperation("Room", roomId);
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error deleting room: {RoomId}", roomId);
                return false;
            }
        }

        // Locations
        public async Task<List<LocationModel>> GetLocationsAsync()
        {
            await InitializeAsync();
            return await _database!.Table<LocationModel>().ToListAsync();
        }

        public async Task<bool> CreateLocationAsync(LocationModel location)
        {
            await InitializeAsync();
            try
            {
                await _database!.InsertAsync(location);
                await AddCreateSyncOperation("Location", location);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error creating location: {LocationName}", location.Name);
                return false;
            }
        }

        public async Task<bool> UpdateLocationAsync(LocationModel location)
        {
            await InitializeAsync();
            try
            {
                await _database!.UpdateAsync(location);
                await AddUpdateSyncOperation("Location", location.Id, location);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error updating location: {LocationId}", location.Id);
                return false;
            }
        }

        public async Task<bool> DeleteLocationAsync(int locationId)
        {
            await InitializeAsync();
            try
            {
                var location = await _database!.Table<LocationModel>().Where(l => l.Id == locationId).FirstOrDefaultAsync();
                if (location != null)
                {
                    await _database.DeleteAsync(location);
                    await AddDeleteSyncOperation("Location", locationId);
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error deleting location: {LocationId}", locationId);
                return false;
            }
        }

        // CheckInOut
        public async Task<List<CheckInOut>> GetCheckInOutsAsync()
        {
            await InitializeAsync();
            return await _database!.Table<CheckInOut>().ToListAsync();
        }

        public async Task<List<CheckInOut>> GetActiveGuestsAsync()
        {
            await InitializeAsync();
            return await _database!.Table<CheckInOut>()
                .Where(c => c.CheckOutDate == null && c.CheckOutTime == null)
                .ToListAsync();
        }

        public async Task<CheckInOut?> GetCheckInOutByIdAsync(int id)
        {
            await InitializeAsync();
            return await _database!.Table<CheckInOut>().Where(c => c.Id == id).FirstOrDefaultAsync();
        }

        public async Task<bool> CreateCheckInOutAsync(CheckInOut checkInOut)
        {
            await InitializeAsync();
            try
            {
                await _database!.InsertAsync(checkInOut);
                await AddCreateSyncOperation("CheckInOut", checkInOut);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error creating check-in/out: {GuestName}", checkInOut.GuestName);
                return false;
            }
        }

        public async Task<bool> UpdateCheckInOutAsync(CheckInOut checkInOut)
        {
            await InitializeAsync();
            try
            {
                await _database!.UpdateAsync(checkInOut);
                await AddUpdateSyncOperation("CheckInOut", checkInOut.Id, checkInOut);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error updating check-in/out: {CheckInOutId}", checkInOut.Id);
                return false;
            }
        }

        public async Task<bool> DeleteCheckInOutAsync(int checkInOutId)
        {
            await InitializeAsync();
            try
            {
                var checkInOut = await GetCheckInOutByIdAsync(checkInOutId);
                if (checkInOut != null)
                {
                    await _database!.DeleteAsync(checkInOut);
                    await AddDeleteSyncOperation("CheckInOut", checkInOutId);
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error deleting check-in/out: {CheckInOutId}", checkInOutId);
                return false;
            }
        }

        #endregion

        #region ILocalDataStore Implementation

        public async Task<List<SyncOperation>> GetPendingSyncOperationsAsync()
        {
            await InitializeAsync();
            return await _database!.Table<SyncOperation>()
                .Where(op => op.Status == SyncOperationStatus.Pending || 
                            (op.Status == SyncOperationStatus.Failed && op.AttemptCount < op.MaxRetries))
                .OrderBy(op => op.Priority)
                .ThenBy(op => op.CreatedAt)
                .ToListAsync();
        }

        public async Task<bool> AddSyncOperationAsync(SyncOperation operation)
        {
            await InitializeAsync();
            try
            {
                await _database!.InsertAsync(operation);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error adding sync operation: {OperationType} {EntityType}", 
                    operation.OperationType, operation.EntityType);
                return false;
            }
        }

        public async Task<bool> UpdateSyncOperationAsync(SyncOperation operation)
        {
            await InitializeAsync();
            try
            {
                await _database!.UpdateAsync(operation);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error updating sync operation: {OperationId}", operation.Id);
                return false;
            }
        }

        public async Task<bool> DeleteSyncOperationAsync(int operationId)
        {
            await InitializeAsync();
            try
            {
                var operation = await _database!.Table<SyncOperation>().Where(op => op.Id == operationId).FirstOrDefaultAsync();
                if (operation != null)
                {
                    await _database.DeleteAsync(operation);
                    return true;
                }
                return false;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error deleting sync operation: {OperationId}", operationId);
                return false;
            }
        }

        public async Task<int> GetPendingSyncCountAsync()
        {
            await InitializeAsync();
            return await _database!.Table<SyncOperation>()
                .CountAsync(op => op.Status == SyncOperationStatus.Pending || 
                                 (op.Status == SyncOperationStatus.Failed && op.AttemptCount < op.MaxRetries));
        }

        public async Task ClearSyncedOperationsAsync(TimeSpan olderThan)
        {
            await InitializeAsync();
            var cutoffDate = DateTime.UtcNow - olderThan;
            
            var syncedOperations = await _database!.Table<SyncOperation>()
                .Where(op => op.Status == SyncOperationStatus.Synced && op.SyncedAt < cutoffDate)
                .ToListAsync();

            foreach (var operation in syncedOperations)
            {
                await _database.DeleteAsync(operation);
            }

            _logger?.LogInformation("Cleared {Count} old synced operations", syncedOperations.Count);
        }

        public async Task<long> GetDatabaseSizeAsync()
        {
            try
            {
                var fileInfo = new FileInfo(_databasePath);
                return fileInfo.Exists ? fileInfo.Length : 0;
            }
            catch
            {
                return 0;
            }
        }

        public async Task<Dictionary<string, int>> GetEntityCountsAsync()
        {
            await InitializeAsync();
            return new Dictionary<string, int>
            {
                ["Users"] = await _database!.Table<User>().CountAsync(),
                ["Rooms"] = await _database.Table<Room>().CountAsync(),
                ["Locations"] = await _database.Table<LocationModel>().CountAsync(),
                ["CheckInOuts"] = await _database.Table<CheckInOut>().CountAsync(),
                ["SyncOperations"] = await _database.Table<SyncOperation>().CountAsync()
            };
        }

        #endregion

        #region Private Helper Methods

        private async Task AddCreateSyncOperation<T>(string entityType, T entity) where T : class
        {
            var operation = new SyncOperation
            {
                IdempotencyToken = Guid.NewGuid().ToString(),
                OperationType = SyncOperationType.Create,
                EntityType = entityType,
                Priority = GetEntityPriority(entityType)
            };
            operation.SetPayload(entity);
            await AddSyncOperationAsync(operation);
        }

        private async Task AddUpdateSyncOperation<T>(string entityType, int entityId, T entity) where T : class
        {
            var operation = new SyncOperation
            {
                IdempotencyToken = Guid.NewGuid().ToString(),
                OperationType = SyncOperationType.Update,
                EntityType = entityType,
                EntityId = entityId,
                Priority = GetEntityPriority(entityType)
            };
            operation.SetPayload(entity);
            await AddSyncOperationAsync(operation);
        }

        private async Task AddDeleteSyncOperation(string entityType, int entityId)
        {
            var operation = new SyncOperation
            {
                IdempotencyToken = Guid.NewGuid().ToString(),
                OperationType = SyncOperationType.Delete,
                EntityType = entityType,
                EntityId = entityId,
                Priority = GetEntityPriority(entityType),
                PayloadJson = "{}"
            };
            await AddSyncOperationAsync(operation);
        }

        private static int GetEntityPriority(string entityType)
        {
            return entityType switch
            {
                "Location" => 10,
                "Room" => 8,
                "User" => 6,
                "CheckInOut" => 4,
                _ => 1
            };
        }

        #endregion

        #region IDisposable

        public void Dispose()
        {
            if (!_disposed)
            {
                _database?.CloseAsync().Wait();
                _semaphore?.Dispose();
                _disposed = true;
            }
        }

        #endregion
    }
}
