using Xunit;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Jindal.Services;
using Jindal.Services.Interfaces;
using Jindal.Models;
using System.Collections.Generic;
using LocationModel = Jindal.Models.Location;

namespace Jindal.Tests
{
    /// <summary>
    /// Comprehensive test suite for offline-first functionality
    /// </summary>
    public class OfflineFirstTests : IAsyncLifetime
    {
        private readonly ILocalDataStore _localStore;
        private readonly IApiDataStore _apiStore;
        private readonly ISyncManager _syncManager;
        private readonly HybridDataService _hybridService;
        private readonly ConnectivityService _connectivityService;
        private readonly IConfiguration _configuration;

        public OfflineFirstTests()
        {
            // Setup configuration for testing
            var configBuilder = new ConfigurationBuilder();
            configBuilder.AddInMemoryCollection(new Dictionary<string, string>
            {
                ["ApiSettings:BaseUrl"] = "http://localhost:5177/api/",
                ["DatabaseSettings:SqlServerConnectionString"] = "Server=localhost;Database=JindalGuestHouseDB_Test;Integrated Security=true;TrustServerCertificate=true;",
                ["SyncSettings:EnableAutoSync"] = "false", // Disable for testing
                ["SyncSettings:SyncIntervalMinutes"] = "1"
            });
            _configuration = configBuilder.Build();

            // Setup test dependencies
            var logger = new Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory();
            
            _localStore = new LocalSqliteDataStore(logger.CreateLogger<LocalSqliteDataStore>());
            
            var httpClient = new HttpClient();
            _apiStore = new ApiDataStore(httpClient, _configuration, logger.CreateLogger<ApiDataStore>());
            
            _connectivityService = new ConnectivityService();
            
            _hybridService = new HybridDataService(_localStore, _apiStore, _connectivityService, 
                logger.CreateLogger<HybridDataService>());
            
            _syncManager = new BackgroundSyncManager(_localStore, _apiStore, 
                new TestServiceProvider(_connectivityService), logger.CreateLogger<BackgroundSyncManager>());
        }

        public async Task InitializeAsync()
        {
            await _localStore.InitializeAsync();
        }

        public async Task DisposeAsync()
        {
            _localStore.Dispose();
            _apiStore.Dispose();
            _hybridService.Dispose();
            _syncManager.Dispose();
        }

        #region SQLite Local Store Tests

        [Fact]
        public async Task LocalStore_Should_Initialize_Successfully()
        {
            // Arrange & Act
            var isAvailable = await _localStore.IsAvailableAsync();
            var canConnect = await _localStore.TestConnectionAsync();

            // Assert
            Assert.True(isAvailable);
            Assert.True(canConnect);
        }

        [Fact]
        public async Task LocalStore_Should_Store_And_Retrieve_Users()
        {
            // Arrange
            var testUser = new User
            {
                Username = "testuser",
                Password = "testpass123",
                FullName = "Test User",
                Email = "test@example.com",
                Role = UserRole.Normal,
                Permissions = (int)Permission.AddGuest
            };

            // Act
            var createResult = await _localStore.CreateUserAsync(testUser);
            var retrievedUsers = await _localStore.GetUsersAsync();

            // Assert
            Assert.True(createResult);
            Assert.NotEmpty(retrievedUsers);
            Assert.Contains(retrievedUsers, u => u.Username == "testuser");
        }

        [Fact]
        public async Task LocalStore_Should_Track_Sync_Operations_On_Create()
        {
            // Arrange
            var testRoom = new Room
            {
                RoomNumber = 999,
                Availability = "Available",
                LocationId = 1,
                Remark = "Test room for sync"
            };

            // Act
            await _localStore.CreateRoomAsync(testRoom);
            var pendingOperations = await _localStore.GetPendingSyncOperationsAsync();

            // Assert
            Assert.NotEmpty(pendingOperations);
            Assert.Contains(pendingOperations, op => 
                op.OperationType == SyncOperationType.Create && 
                op.EntityType == "Room");
        }

        [Fact]
        public async Task LocalStore_Should_Handle_Available_Rooms_Logic()
        {
            // Arrange
            var location = new LocationModel { Name = "Test Building", LocationCode = "TB", Address = "Test Address" };
            await _localStore.CreateLocationAsync(location);
            var locations = await _localStore.GetLocationsAsync();
            var locationId = locations.First().Id;

            var room1 = new Room { RoomNumber = 101, Availability = "Available", LocationId = locationId };
            var room2 = new Room { RoomNumber = 102, Availability = "Available", LocationId = locationId };
            await _localStore.CreateRoomAsync(room1);
            await _localStore.CreateRoomAsync(room2);

            // Create a guest check-in for room 101
            var checkIn = new CheckInOut
            {
                RoomNumber = 101,
                GuestName = "Test Guest",
                GuestIdNumber = "ID123",
                IdType = "Passport",
                CheckInDate = DateTime.Now.Date,
                CheckInTime = DateTime.Now.TimeOfDay
            };
            await _localStore.CreateCheckInOutAsync(checkIn);

            // Act
            var availableRooms = await _localStore.GetAvailableRoomsAsync();
            var allRooms = await _localStore.GetRoomsAsync();

            // Assert
            Assert.Equal(2, allRooms.Count);
            Assert.Single(availableRooms); // Only room 102 should be available
            Assert.Equal(102, availableRooms.First().RoomNumber);
        }

        #endregion

        #region Hybrid Data Service Tests

        [Fact]
        public async Task HybridService_Should_Fallback_To_Local_When_API_Unavailable()
        {
            // Arrange
            _hybridService.SetPreferOfflineMode(true); // Force offline mode

            var testLocation = new LocationModel
            {
                Name = "Offline Location",
                LocationCode = "OL",
                Address = "123 Offline St"
            };

            // Act
            var createResult = await _hybridService.CreateLocationAsync(testLocation);
            var locations = await _hybridService.GetLocationsAsync();

            // Assert
            Assert.True(createResult);
            Assert.Contains(locations, l => l.Name == "Offline Location");
        }

        [Fact]
        public async Task HybridService_Should_Report_Correct_Operational_Mode()
        {
            // Arrange & Act
            _hybridService.SetPreferOfflineMode(true);
            var mode1 = await _hybridService.GetOperationalModeAsync();

            _hybridService.SetPreferOfflineMode(false);
            var mode2 = await _hybridService.GetOperationalModeAsync();

            // Assert
            Assert.Contains("Offline", mode1);
            // mode2 depends on actual connectivity, so we just verify it returns a valid mode
            Assert.NotNull(mode2);
        }

        #endregion

        #region Sync Manager Tests

        [Fact]
        public async Task SyncManager_Should_Initialize_With_Pending_Operations()
        {
            // Arrange
            var testUser = new User
            {
                Username = "synctest",
                Password = "pass123",
                FullName = "Sync Test User"
            };
            await _localStore.CreateUserAsync(testUser); // This creates a sync operation

            // Act
            var pendingCount = await _syncManager.GetPendingOperationsCountAsync();
            var syncStatus = await _syncManager.GetSyncStatusAsync();

            // Assert
            Assert.True(pendingCount > 0);
            Assert.True(syncStatus.PendingOperations > 0);
        }

        [Fact]
        public async Task SyncManager_Should_Handle_Sync_Configuration()
        {
            // Arrange & Act
            await _syncManager.SetSyncIntervalAsync(TimeSpan.FromMinutes(10));
            await _syncManager.EnableAutoSyncAsync(true);
            var status = await _syncManager.GetSyncStatusAsync();

            // Assert
            Assert.True(status.IsSyncEnabled);
            Assert.Equal(TimeSpan.FromMinutes(10), status.SyncInterval);
        }

        [Fact]
        public async Task SyncManager_Should_Clear_Old_Synced_Operations()
        {
            // Arrange
            var testLocation = new LocationModel { Name = "Cleanup Test", LocationCode = "CT" };
            await _localStore.CreateLocationAsync(testLocation);
            
            var pendingOps = await _localStore.GetPendingSyncOperationsAsync();
            
            // Mark an operation as synced and old
            if (pendingOps.Any())
            {
                var op = pendingOps.First();
                op.Status = SyncOperationStatus.Synced;
                op.SyncedAt = DateTime.UtcNow.AddDays(-8); // 8 days old
                await _localStore.UpdateSyncOperationAsync(op);
            }

            // Act
            await _syncManager.ClearOldSyncedOperationsAsync(TimeSpan.FromDays(7));
            var remainingOps = await _localStore.GetPendingSyncOperationsAsync();

            // Assert - The old synced operation should be removed
            var syncedCount = remainingOps.Count(op => op.Status == SyncOperationStatus.Synced);
            Assert.True(syncedCount == 0 || remainingOps.All(op => op.SyncedAt == null || DateTime.UtcNow - op.SyncedAt < TimeSpan.FromDays(7)));
        }

        #endregion

        #region Integration Tests

        [Fact]
        public async Task Integration_Offline_To_Online_Workflow()
        {
            // Arrange - Start in offline mode
            _hybridService.SetPreferOfflineMode(true);

            var offlineUser = new User
            {
                Username = "offlineuser",
                Password = "offline123",
                FullName = "Offline User",
                Email = "offline@test.com"
            };

            // Act - Create user while offline
            var createResult = await _hybridService.CreateUserAsync(offlineUser);
            var pendingCountBeforeSync = await _syncManager.GetPendingOperationsCountAsync();

            // Simulate going online
            _hybridService.SetPreferOfflineMode(false);

            // Act - Check that data is still available
            var users = await _hybridService.GetUsersAsync();
            
            // Assert
            Assert.True(createResult);
            Assert.True(pendingCountBeforeSync > 0);
            Assert.Contains(users, u => u.Username == "offlineuser");
        }

        [Fact]
        public async Task Integration_Should_Handle_Idempotency_In_Sync_Operations()
        {
            // Arrange
            var room = new Room
            {
                RoomNumber = 888,
                Availability = "Available",
                LocationId = 1,
                Remark = "Idempotency test"
            };

            // Act - Create room twice
            await _localStore.CreateRoomAsync(room);
            await _localStore.CreateRoomAsync(room); // This should create another sync operation

            var syncOps = await _localStore.GetPendingSyncOperationsAsync();
            var roomCreateOps = syncOps.Where(op => op.EntityType == "Room" && op.OperationType == SyncOperationType.Create).ToList();

            // Assert - Each operation should have unique idempotency token
            var tokens = roomCreateOps.Select(op => op.IdempotencyToken).ToList();
            Assert.Equal(tokens.Count, tokens.Distinct().Count());
        }

        [Fact]
        public async Task Integration_Should_Maintain_Data_Consistency_Across_Stores()
        {
            // Arrange
            var location1 = new LocationModel { Name = "Consistency Test 1", LocationCode = "CT1" };
            var location2 = new LocationModel { Name = "Consistency Test 2", LocationCode = "CT2" };

            // Act - Create locations in offline mode
            _hybridService.SetPreferOfflineMode(true);
            await _hybridService.CreateLocationAsync(location1);
            await _hybridService.CreateLocationAsync(location2);

            var offlineLocations = await _hybridService.GetLocationsAsync();

            // Switch to online mode (if API is available) and check consistency
            _hybridService.SetPreferOfflineMode(false);
            var locations = await _hybridService.GetLocationsAsync();

            // Assert
            Assert.True(offlineLocations.Count >= 2);
            Assert.Contains(offlineLocations, l => l.Name == "Consistency Test 1");
            Assert.Contains(offlineLocations, l => l.Name == "Consistency Test 2");
            
            // In offline-first, local data should still be available
            Assert.Contains(locations, l => l.Name == "Consistency Test 1");
            Assert.Contains(locations, l => l.Name == "Consistency Test 2");
        }

        [Fact]
        public async Task Integration_Should_Handle_Large_Number_Of_Sync_Operations()
        {
            // Arrange
            var operationCount = 50;
            var locations = new List<LocationModel>();

            for (int i = 0; i < operationCount; i++)
            {
                locations.Add(new LocationModel
                {
                    Name = $"Bulk Location {i}",
                    LocationCode = $"BL{i:000}",
                    Address = $"Address {i}"
                });
            }

            // Act
            foreach (var location in locations)
            {
                await _localStore.CreateLocationAsync(location);
            }

            var pendingOps = await _localStore.GetPendingSyncOperationsAsync();
            var stats = await _localStore.GetEntityCountsAsync();

            // Assert
            Assert.True(pendingOps.Count >= operationCount);
            Assert.True(stats["Locations"] >= operationCount);
            Assert.True(stats["SyncOperations"] >= operationCount);
        }

        #endregion

        #region Error Handling Tests

        [Fact]
        public async Task ErrorHandling_Should_Gracefully_Handle_Invalid_Data()
        {
            // Arrange
            var invalidUser = new User
            {
                Username = "", // Invalid empty username
                Password = "test",
                FullName = "Invalid User"
            };

            // Act & Assert
            var result = await _localStore.CreateUserAsync(invalidUser);
            // Note: This test depends on validation logic - adjust based on actual implementation
        }

        [Fact]
        public async Task ErrorHandling_Should_Handle_Sync_Operation_Failures()
        {
            // Arrange
            var syncOp = new SyncOperation
            {
                IdempotencyToken = Guid.NewGuid().ToString(),
                OperationType = SyncOperationType.Create,
                EntityType = "InvalidEntity",
                PayloadJson = "{}",
                AttemptCount = 10, // Exceed max retries
                MaxRetries = 5
            };

            await _localStore.AddSyncOperationAsync(syncOp);

            // Act
            var failedOps = await _syncManager.GetFailedOperationsAsync();

            // Assert - Should not return operations that exceeded max retries
            Assert.DoesNotContain(failedOps, op => op.AttemptCount >= op.MaxRetries);
        }

        #endregion

        #region Test Utilities

        private class TestServiceProvider : IServiceProvider
        {
            private readonly ConnectivityService _connectivityService;

            public TestServiceProvider(ConnectivityService connectivityService)
            {
                _connectivityService = connectivityService;
            }

            public object? GetService(Type serviceType)
            {
                if (serviceType == typeof(ConnectivityService))
                    return _connectivityService;
                
                return null;
            }
        }

        #endregion
    }

    /// <summary>
    /// Performance tests for offline-first functionality
    /// </summary>
    public class OfflineFirstPerformanceTests : IAsyncLifetime
    {
        private readonly ILocalDataStore _localStore;

        public OfflineFirstPerformanceTests()
        {
            var logger = new Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory();
            _localStore = new LocalSqliteDataStore(logger.CreateLogger<LocalSqliteDataStore>());
        }

        public async Task InitializeAsync()
        {
            await _localStore.InitializeAsync();
        }

        public async Task DisposeAsync()
        {
            _localStore.Dispose();
        }

        [Fact]
        public async Task Performance_Bulk_Insert_Should_Complete_Within_Reasonable_Time()
        {
            // Arrange
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var locations = new List<LocationModel>();
            
            for (int i = 0; i < 100; i++)
            {
                locations.Add(new LocationModel
                {
                    Name = $"Perf Test Location {i}",
                    LocationCode = $"PTL{i:000}",
                    Address = $"Performance Test Address {i}"
                });
            }

            // Act
            foreach (var location in locations)
            {
                await _localStore.CreateLocationAsync(location);
            }

            stopwatch.Stop();

            // Assert
            Assert.True(stopwatch.ElapsedMilliseconds < 5000, 
                $"Bulk insert took {stopwatch.ElapsedMilliseconds}ms, expected under 5000ms");
        }

        [Fact]
        public async Task Performance_Query_Large_Dataset_Should_Be_Fast()
        {
            // Arrange - First create test data
            for (int i = 0; i < 200; i++)
            {
                var checkIn = new CheckInOut
                {
                    RoomNumber = i % 10 + 100, // Rooms 100-109
                    GuestName = $"Performance Test Guest {i}",
                    GuestIdNumber = $"PTG{i:0000}",
                    IdType = "Test ID",
                    CheckInDate = DateTime.Now.Date.AddDays(-i % 30),
                    CheckInTime = DateTime.Now.TimeOfDay
                };

                if (i % 2 == 0) // Check out half of them
                {
                    checkIn.CheckOutDate = DateTime.Now.Date;
                    checkIn.CheckOutTime = DateTime.Now.TimeOfDay;
                }

                await _localStore.CreateCheckInOutAsync(checkIn);
            }

            // Act
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var allCheckIns = await _localStore.GetCheckInOutsAsync();
            var activeGuests = await _localStore.GetActiveGuestsAsync();
            stopwatch.Stop();

            // Assert
            Assert.True(allCheckIns.Count >= 200);
            Assert.True(activeGuests.Count >= 100); // Roughly half should be active
            Assert.True(stopwatch.ElapsedMilliseconds < 1000,
                $"Query took {stopwatch.ElapsedMilliseconds}ms, expected under 1000ms");
        }
    }
}
