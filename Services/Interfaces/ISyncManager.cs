using Jindal.Models;

namespace Jindal.Services.Interfaces
{
    /// <summary>
    /// Background sync manager for offline-first operations
    /// </summary>
    public interface ISyncManager
    {
        // Sync status
        bool IsSyncInProgress { get; }
        DateTime? LastSyncAttempt { get; }
        DateTime? LastSuccessfulSync { get; }
        int PendingOperationsCount { get; }
        
        // Sync events
        event EventHandler<SyncStatusChangedEventArgs>? SyncStatusChanged;
        event EventHandler<SyncOperationCompletedEventArgs>? SyncOperationCompleted;
        event EventHandler<SyncConflictEventArgs>? ConflictDetected;

        // Manual sync control
        Task StartSyncAsync();
        Task StopSyncAsync();
        Task<bool> SyncNowAsync();
        
        // Configuration
        Task SetSyncIntervalAsync(TimeSpan interval);
        Task EnableAutoSyncAsync(bool enabled);
        
        // Monitoring
        Task<SyncStatus> GetSyncStatusAsync();
        Task<List<SyncOperation>> GetFailedOperationsAsync();
        Task<int> GetPendingOperationsCountAsync();
        Task RetryFailedOperationsAsync();
        Task ClearOldSyncedOperationsAsync(TimeSpan olderThan);
        
        // Force operations (for testing)
        Task ForceFullSyncAsync();
        Task ClearAllPendingOperationsAsync();
    }

    /// <summary>
    /// Sync status information
    /// </summary>
    public class SyncStatus
    {
        public bool IsOnline { get; set; }
        public bool IsSyncEnabled { get; set; }
        public bool IsSyncInProgress { get; set; }
        public DateTime? LastSyncAttempt { get; set; }
        public DateTime? LastSuccessfulSync { get; set; }
        public TimeSpan SyncInterval { get; set; }
        public int PendingOperations { get; set; }
        public int FailedOperations { get; set; }
        public string? LastError { get; set; }
        public Dictionary<string, object> Statistics { get; set; } = new();
    }

    /// <summary>
    /// Event args for sync status changes
    /// </summary>
    public class SyncStatusChangedEventArgs : EventArgs
    {
        public SyncStatusType StatusType { get; set; }
        public string Message { get; set; } = string.Empty;
        public Exception? Exception { get; set; }
        public Dictionary<string, object> AdditionalData { get; set; } = new();
    }

    /// <summary>
    /// Event args for completed sync operations
    /// </summary>
    public class SyncOperationCompletedEventArgs : EventArgs
    {
        public SyncOperation Operation { get; set; } = null!;
        public bool Success { get; set; }
        public string? ErrorMessage { get; set; }
        public TimeSpan Duration { get; set; }
    }

    /// <summary>
    /// Event args for sync conflicts
    /// </summary>
    public class SyncConflictEventArgs : EventArgs
    {
        public SyncOperation Operation { get; set; } = null!;
        public string ConflictReason { get; set; } = string.Empty;
        public string? LocalData { get; set; }
        public string? ServerData { get; set; }
        public SyncConflictResolution? Resolution { get; set; }
    }

    public enum SyncStatusType
    {
        Started,
        InProgress,
        Completed,
        Failed,
        ConnectivityChanged,
        ConflictDetected,
        OperationCompleted
    }
}
