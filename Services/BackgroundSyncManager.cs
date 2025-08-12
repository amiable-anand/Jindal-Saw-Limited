using Jindal.Models;
using Jindal.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using System.ComponentModel;
using LocationModel = Jindal.Models.Location;

namespace Jindal.Services
{
    /// <summary>
    /// Background sync manager with automatic retry and conflict resolution
    /// </summary>
    public class BackgroundSyncManager : ISyncManager, IDisposable
    {
        private readonly ILocalDataStore _localStore;
        private readonly IApiDataStore _apiStore;
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<BackgroundSyncManager>? _logger;
        
        private Timer? _syncTimer;
        private readonly SemaphoreSlim _syncSemaphore = new(1, 1);
        private CancellationTokenSource? _cancellationTokenSource;
        
        private bool _isDisposed = false;
        private bool _isSyncEnabled = true;
        private TimeSpan _syncInterval = TimeSpan.FromMinutes(5); // Default sync interval
        
        // Sync status tracking
        private bool _isSyncInProgress = false;
        private DateTime? _lastSyncAttempt;
        private DateTime? _lastSuccessfulSync;
        private int _pendingOperationsCount = 0;
        private string? _lastError;

        // Events
        public event EventHandler<SyncStatusChangedEventArgs>? SyncStatusChanged;
        public event EventHandler<SyncOperationCompletedEventArgs>? SyncOperationCompleted;
        public event EventHandler<SyncConflictEventArgs>? ConflictDetected;

        // Properties
        public bool IsSyncInProgress => _isSyncInProgress;
        public DateTime? LastSyncAttempt => _lastSyncAttempt;
        public DateTime? LastSuccessfulSync => _lastSuccessfulSync;
        public int PendingOperationsCount => _pendingOperationsCount;

        public BackgroundSyncManager(
            ILocalDataStore localStore,
            IApiDataStore apiStore,
            IServiceProvider serviceProvider,
            ILogger<BackgroundSyncManager>? logger = null)
        {
            _localStore = localStore ?? throw new ArgumentNullException(nameof(localStore));
            _apiStore = apiStore ?? throw new ArgumentNullException(nameof(apiStore));
            _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            _logger = logger;

            // Initialize connectivity monitoring
            _ = InitializeAsync();
        }

        private async Task InitializeAsync()
        {
            try
            {
                await _localStore.InitializeAsync();
                _pendingOperationsCount = await _localStore.GetPendingSyncCountAsync();
                
                // Monitor connectivity changes
                var connectivityService = _serviceProvider.GetService<ConnectivityService>();
                if (connectivityService != null)
                {
                    connectivityService.ConnectivityChanged += OnConnectivityChanged;
                }

                _logger?.LogInformation("BackgroundSyncManager initialized with {PendingCount} pending operations", _pendingOperationsCount);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Failed to initialize BackgroundSyncManager");
            }
        }

        #region ISyncManager Implementation

        public async Task StartSyncAsync()
        {
            if (_isDisposed)
                return;

            try
            {
                _cancellationTokenSource = new CancellationTokenSource();
                
                if (_isSyncEnabled && _syncTimer == null)
                {
                    _syncTimer = new Timer(async _ => await PerformBackgroundSync(), 
                        null, TimeSpan.Zero, _syncInterval);
                    
                    await OnSyncStatusChanged(SyncStatusType.Started, "Background sync started");
                    _logger?.LogInformation("Background sync started with interval: {Interval}", _syncInterval);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error starting sync");
                await OnSyncStatusChanged(SyncStatusType.Failed, $"Failed to start sync: {ex.Message}", ex);
            }
        }

        public async Task StopSyncAsync()
        {
            try
            {
                _syncTimer?.Dispose();
                _syncTimer = null;
                
                _cancellationTokenSource?.Cancel();
                _cancellationTokenSource?.Dispose();
                _cancellationTokenSource = null;

                await OnSyncStatusChanged(SyncStatusType.Completed, "Background sync stopped");
                _logger?.LogInformation("Background sync stopped");
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error stopping sync");
            }
        }

        public async Task<bool> SyncNowAsync()
        {
            if (_isDisposed)
                return false;

            return await PerformSyncWithSemaphore();
        }

        public async Task SetSyncIntervalAsync(TimeSpan interval)
        {
            _syncInterval = interval;
            
            if (_syncTimer != null)
            {
                await StopSyncAsync();
                await StartSyncAsync();
            }

            _logger?.LogInformation("Sync interval changed to: {Interval}", interval);
        }

        public async Task EnableAutoSyncAsync(bool enabled)
        {
            _isSyncEnabled = enabled;
            
            if (enabled && _syncTimer == null)
            {
                await StartSyncAsync();
            }
            else if (!enabled && _syncTimer != null)
            {
                await StopSyncAsync();
            }

            _logger?.LogInformation("Auto sync {Status}", enabled ? "enabled" : "disabled");
        }

        public async Task<SyncStatus> GetSyncStatusAsync()
        {
            var isOnline = await _apiStore.IsAvailableAsync();
            var failedOps = await GetFailedOperationsAsync();
            
            return new SyncStatus
            {
                IsOnline = isOnline,
                IsSyncEnabled = _isSyncEnabled,
                IsSyncInProgress = _isSyncInProgress,
                LastSyncAttempt = _lastSyncAttempt,
                LastSuccessfulSync = _lastSuccessfulSync,
                SyncInterval = _syncInterval,
                PendingOperations = _pendingOperationsCount,
                FailedOperations = failedOps.Count,
                LastError = _lastError,
                Statistics = await GetSyncStatistics()
            };
        }

        public async Task<List<SyncOperation>> GetFailedOperationsAsync()
        {
            var allPending = await _localStore.GetPendingSyncOperationsAsync();
            return allPending.Where(op => op.Status == SyncOperationStatus.Failed && op.CanRetry()).ToList();
        }

        public async Task<int> GetPendingOperationsCountAsync()
        {
            _pendingOperationsCount = await _localStore.GetPendingSyncCountAsync();
            return _pendingOperationsCount;
        }

        public async Task RetryFailedOperationsAsync()
        {
            var failedOps = await GetFailedOperationsAsync();
            _logger?.LogInformation("Retrying {Count} failed operations", failedOps.Count);

            foreach (var operation in failedOps)
            {
                operation.Status = SyncOperationStatus.Pending;
                operation.LastError = null;
                await _localStore.UpdateSyncOperationAsync(operation);
            }

            // Trigger immediate sync
            _ = Task.Run(async () => await SyncNowAsync());
        }

        public async Task ClearOldSyncedOperationsAsync(TimeSpan olderThan)
        {
            await _localStore.ClearSyncedOperationsAsync(olderThan);
            _logger?.LogInformation("Cleared synced operations older than {Duration}", olderThan);
        }

        public async Task ForceFullSyncAsync()
        {
            _logger?.LogWarning("Force full sync requested - this will clear all pending operations and re-sync everything");
            await ClearAllPendingOperationsAsync();
            
            // Force a complete sync (this would need to be implemented based on business requirements)
            await OnSyncStatusChanged(SyncStatusType.Started, "Force full sync initiated");
            await SyncNowAsync();
        }

        public async Task ClearAllPendingOperationsAsync()
        {
            var pendingOps = await _localStore.GetPendingSyncOperationsAsync();
            foreach (var op in pendingOps)
            {
                await _localStore.DeleteSyncOperationAsync(op.Id);
            }
            
            _pendingOperationsCount = 0;
            _logger?.LogWarning("Cleared {Count} pending sync operations", pendingOps.Count);
        }

        #endregion

        #region Private Methods

        private async Task PerformBackgroundSync()
        {
            if (_cancellationTokenSource?.Token.IsCancellationRequested == true)
                return;

            await PerformSyncWithSemaphore();
        }

        private async Task<bool> PerformSyncWithSemaphore()
        {
            await _syncSemaphore.WaitAsync();
            try
            {
                return await PerformSyncInternal();
            }
            finally
            {
                _syncSemaphore.Release();
            }
        }

        private async Task<bool> PerformSyncInternal()
        {
            if (_isSyncInProgress)
            {
                _logger?.LogDebug("Sync already in progress, skipping");
                return false;
            }

            var startTime = DateTime.UtcNow;
            _isSyncInProgress = true;
            _lastSyncAttempt = startTime;
            _lastError = null;

            try
            {
                await OnSyncStatusChanged(SyncStatusType.InProgress, "Sync started");

                // Check if API is available
                var isApiAvailable = await _apiStore.IsAvailableAsync();
                if (!isApiAvailable)
                {
                    _logger?.LogDebug("API not available, skipping sync");
                    await OnSyncStatusChanged(SyncStatusType.Failed, "API not available");
                    return false;
                }

                // Get pending operations
                var pendingOperations = await _localStore.GetPendingSyncOperationsAsync();
                _pendingOperationsCount = pendingOperations.Count;

                if (pendingOperations.Count == 0)
                {
                    _logger?.LogDebug("No pending operations to sync");
                    _lastSuccessfulSync = DateTime.UtcNow;
                    await OnSyncStatusChanged(SyncStatusType.Completed, "No operations to sync");
                    return true;
                }

                _logger?.LogInformation("Starting sync of {Count} pending operations", pendingOperations.Count);

                var successCount = 0;
                var failureCount = 0;

                // Process operations in priority order
                foreach (var operation in pendingOperations)
                {
                    if (_cancellationTokenSource?.Token.IsCancellationRequested == true)
                        break;

                    var operationStartTime = DateTime.UtcNow;
                    operation.Status = SyncOperationStatus.InProgress;
                    operation.LastAttemptAt = operationStartTime;
                    operation.AttemptCount++;
                    await _localStore.UpdateSyncOperationAsync(operation);

                    try
                    {
                        var success = await ProcessSyncOperation(operation);
                        var duration = DateTime.UtcNow - operationStartTime;

                        if (success)
                        {
                            operation.Status = SyncOperationStatus.Synced;
                            operation.SyncedAt = DateTime.UtcNow;
                            operation.LastError = null;
                            successCount++;
                            
                            await OnSyncOperationCompleted(operation, true, null, duration);
                            _logger?.LogDebug("Successfully synced operation {Id}: {Type} {EntityType}", 
                                operation.Id, operation.OperationType, operation.EntityType);
                        }
                        else
                        {
                            await HandleSyncOperationFailure(operation, "Operation failed", duration);
                            failureCount++;
                        }

                        await _localStore.UpdateSyncOperationAsync(operation);
                    }
                    catch (Exception ex)
                    {
                        var duration = DateTime.UtcNow - operationStartTime;
                        await HandleSyncOperationFailure(operation, ex.Message, duration);
                        await _localStore.UpdateSyncOperationAsync(operation);
                        failureCount++;

                        _logger?.LogError(ex, "Error processing sync operation {Id}: {Type} {EntityType}", 
                            operation.Id, operation.OperationType, operation.EntityType);
                    }
                }

                // Update pending count
                _pendingOperationsCount = await _localStore.GetPendingSyncCountAsync();
                
                var totalDuration = DateTime.UtcNow - startTime;
                var message = $"Sync completed: {successCount} successful, {failureCount} failed, {_pendingOperationsCount} remaining";
                
                if (failureCount == 0)
                {
                    _lastSuccessfulSync = DateTime.UtcNow;
                    await OnSyncStatusChanged(SyncStatusType.Completed, message);
                }
                else
                {
                    _lastError = $"{failureCount} operations failed";
                    await OnSyncStatusChanged(SyncStatusType.Failed, message);
                }

                _logger?.LogInformation("Sync completed in {Duration}ms: {Success} successful, {Failed} failed", 
                    totalDuration.TotalMilliseconds, successCount, failureCount);

                return failureCount == 0;
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                await OnSyncStatusChanged(SyncStatusType.Failed, $"Sync failed: {ex.Message}", ex);
                _logger?.LogError(ex, "Sync process failed");
                return false;
            }
            finally
            {
                _isSyncInProgress = false;
            }
        }

        private async Task<bool> ProcessSyncOperation(SyncOperation operation)
        {
            switch (operation.OperationType)
            {
                case SyncOperationType.Create:
                    return await ProcessCreateOperation(operation);
                case SyncOperationType.Update:
                    return await ProcessUpdateOperation(operation);
                case SyncOperationType.Delete:
                    return await ProcessDeleteOperation(operation);
                default:
                    _logger?.LogError("Unknown sync operation type: {Type}", operation.OperationType);
                    return false;
            }
        }

        private async Task<bool> ProcessCreateOperation(SyncOperation operation)
        {
            switch (operation.EntityType)
            {
                case "User":
                    var user = operation.GetPayload<User>();
                    return user != null && await _apiStore.CreateUserAsync(user);
                
                case "Room":
                    var room = operation.GetPayload<Room>();
                    return room != null && await _apiStore.CreateRoomAsync(room);
                
                case "Location":
                    var location = operation.GetPayload<LocationModel>();
                    return location != null && await _apiStore.CreateLocationAsync(location);
                
                case "CheckInOut":
                    var checkInOut = operation.GetPayload<CheckInOut>();
                    return checkInOut != null && await _apiStore.CreateCheckInOutAsync(checkInOut);
                
                default:
                    _logger?.LogError("Unknown entity type for create operation: {EntityType}", operation.EntityType);
                    return false;
            }
        }

        private async Task<bool> ProcessUpdateOperation(SyncOperation operation)
        {
            if (!operation.EntityId.HasValue)
            {
                _logger?.LogError("Update operation missing EntityId: {Id}", operation.Id);
                return false;
            }

            // Check for conflicts
            var conflictResolution = await DetectAndResolveConflicts(operation);
            if (conflictResolution != null && !conflictResolution.Resolved)
            {
                _logger?.LogWarning("Unresolved conflict for operation {Id}: {Reason}", 
                    operation.Id, conflictResolution.ConflictReason);
                return false;
            }

            switch (operation.EntityType)
            {
                case "User":
                    var user = operation.GetPayload<User>();
                    return user != null && await _apiStore.UpdateUserAsync(user);
                
                case "Room":
                    var room = operation.GetPayload<Room>();
                    return room != null && await _apiStore.UpdateRoomAsync(room);
                
                case "Location":
                    var location = operation.GetPayload<LocationModel>();
                    return location != null && await _apiStore.UpdateLocationAsync(location);
                
                case "CheckInOut":
                    var checkInOut = operation.GetPayload<CheckInOut>();
                    return checkInOut != null && await _apiStore.UpdateCheckInOutAsync(checkInOut);
                
                default:
                    _logger?.LogError("Unknown entity type for update operation: {EntityType}", operation.EntityType);
                    return false;
            }
        }

        private async Task<bool> ProcessDeleteOperation(SyncOperation operation)
        {
            if (!operation.EntityId.HasValue)
            {
                _logger?.LogError("Delete operation missing EntityId: {Id}", operation.Id);
                return false;
            }

            switch (operation.EntityType)
            {
                case "User":
                    return await _apiStore.DeleteUserAsync(operation.EntityId.Value);
                case "Room":
                    return await _apiStore.DeleteRoomAsync(operation.EntityId.Value);
                case "Location":
                    return await _apiStore.DeleteLocationAsync(operation.EntityId.Value);
                case "CheckInOut":
                    return await _apiStore.DeleteCheckInOutAsync(operation.EntityId.Value);
                default:
                    _logger?.LogError("Unknown entity type for delete operation: {EntityType}", operation.EntityType);
                    return false;
            }
        }

        private async Task<SyncConflictResolution?> DetectAndResolveConflicts(SyncOperation operation)
        {
            if (!operation.EntityId.HasValue)
                return null;

            try
            {
                // Get current server version
                object? serverVersion = operation.EntityType switch
                {
                    "User" => await _apiStore.GetUserByIdAsync(operation.EntityId.Value),
                    "Room" => (await _apiStore.GetRoomsAsync()).FirstOrDefault(r => r.Id == operation.EntityId.Value),
                    "Location" => (await _apiStore.GetLocationsAsync()).FirstOrDefault(l => l.Id == operation.EntityId.Value),
                    "CheckInOut" => await _apiStore.GetCheckInOutByIdAsync(operation.EntityId.Value),
                    _ => null
                };

                if (serverVersion == null)
                {
                    // Entity was deleted on server
                    return new SyncConflictResolution
                    {
                        Resolved = false,
                        ConflictReason = "Entity deleted on server",
                        Resolution = "ServerWins"
                    };
                }

                // For now, implement simple server-wins strategy
                // Could be enhanced with timestamp comparison, user choice, etc.
                var resolution = new SyncConflictResolution
                {
                    Resolved = true,
                    Resolution = "ServerWins",
                    ConflictReason = "Server version takes precedence"
                };

                await OnConflictDetected(operation, resolution.ConflictReason, operation.PayloadJson, 
                    System.Text.Json.JsonSerializer.Serialize(serverVersion), resolution);

                return resolution;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error detecting conflicts for operation {Id}", operation.Id);
                return null;
            }
        }

        private async Task HandleSyncOperationFailure(SyncOperation operation, string error, TimeSpan duration)
        {
            operation.Status = operation.CanRetry() ? SyncOperationStatus.Failed : SyncOperationStatus.Cancelled;
            operation.LastError = error;
            
            // Exponential backoff for retries
            if (operation.CanRetry())
            {
                var delay = TimeSpan.FromSeconds(Math.Pow(2, operation.AttemptCount));
                _logger?.LogDebug("Operation {Id} will be retried after {Delay}", operation.Id, delay);
            }
            else
            {
                _logger?.LogWarning("Operation {Id} exceeded max retries and was cancelled", operation.Id);
            }

            await OnSyncOperationCompleted(operation, false, error, duration);
        }

        private async Task OnSyncStatusChanged(SyncStatusType statusType, string message, Exception? exception = null)
        {
            var args = new SyncStatusChangedEventArgs
            {
                StatusType = statusType,
                Message = message,
                Exception = exception
            };

            SyncStatusChanged?.Invoke(this, args);
        }

        private async Task OnSyncOperationCompleted(SyncOperation operation, bool success, string? errorMessage, TimeSpan duration)
        {
            var args = new SyncOperationCompletedEventArgs
            {
                Operation = operation,
                Success = success,
                ErrorMessage = errorMessage,
                Duration = duration
            };

            SyncOperationCompleted?.Invoke(this, args);
        }

        private async Task OnConflictDetected(SyncOperation operation, string conflictReason, string localData, string serverData, SyncConflictResolution resolution)
        {
            var args = new SyncConflictEventArgs
            {
                Operation = operation,
                ConflictReason = conflictReason,
                LocalData = localData,
                ServerData = serverData,
                Resolution = resolution
            };

            ConflictDetected?.Invoke(this, args);
        }

        private async Task OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
        {
            await OnSyncStatusChanged(SyncStatusType.ConnectivityChanged, 
                e.IsConnected ? "Connectivity restored" : "Connectivity lost");

            if (e.IsConnected && _isSyncEnabled)
            {
                // Trigger sync when connectivity is restored
                _ = Task.Run(async () => await SyncNowAsync());
            }
        }

        private async Task<Dictionary<string, object>> GetSyncStatistics()
        {
            var entityCounts = await _localStore.GetEntityCountsAsync();
            var dbSize = await _localStore.GetDatabaseSizeAsync();
            
            return new Dictionary<string, object>
            {
                ["DatabaseSize"] = dbSize,
                ["EntityCounts"] = entityCounts,
                ["SyncInterval"] = _syncInterval.TotalMinutes,
                ["LastSyncDuration"] = _lastSyncAttempt != null && _lastSuccessfulSync != null
                    ? (_lastSuccessfulSync - _lastSyncAttempt)?.TotalSeconds ?? 0
                    : 0
            };
        }

        #endregion

        #region IDisposable

        public void Dispose()
        {
            if (!_isDisposed)
            {
                StopSyncAsync().Wait();
                _syncSemaphore?.Dispose();
                _cancellationTokenSource?.Dispose();
                _isDisposed = true;
            }
        }

        #endregion
    }
}
