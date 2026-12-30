using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
#if !DISABLESTEAMWORKS
using Steamworks;
#endif

namespace Wcc.P2P
{
    /// <summary>
    /// 단일 세이브 파일(3개 슬롯 통합)과 Steam Cloud(ISteamRemoteStorage) 간의 양방향 동기화를 담당한다.
    /// 직렬화는 포함하지 않으며 <see cref="LocalSaveFilePath"/>의 파일을 동기/비동기로 동기화한다.
    /// Steam 미실행·클라우드 비활성·DISABLESTEAMWORKS 환경에서도 예외 대신 결과 상태 코드를 반환한다.
    /// </summary>
    public sealed class SteamCloudSaveManager : Singleton<SteamCloudSaveManager>
    {
        public const uint SpacewarAppId = 480;
        public const string DefaultSpacewarCloudPrefix = "wcc2026";
        public const string DefaultSaveFileName = "save.json";

#if !DISABLESTEAMWORKS
        private const int MaxCloudFileSizeBytes = 100 * 1024 * 1024;
        private const int AsyncTimeoutMs = 15000;
        private static readonly byte[] EmptyWriteDummyBuffer = new byte[1];
#endif
        private static SteamCloudSaveManager _activeInstance;

        [Header("세이브 경로 및 Steam Cloud 설정")]
        [SerializeField] private string _localSaveSubfolder = "Saves";
        [SerializeField] private string _saveFileName = DefaultSaveFileName;
        [SerializeField] private bool _isolateSpacewarAppId = true;
        [SerializeField] private SteamCloudConflictPolicy _defaultConflictPolicy = SteamCloudConflictPolicy.NewestWins;

        public string SaveFileName => IsValidFileName(_saveFileName) ? _saveFileName.Trim() : DefaultSaveFileName;

        public string LocalSaveDirectory
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(_customLocalSaveDirectory)) return _customLocalSaveDirectory;
                string root = Application.persistentDataPath;
                return string.IsNullOrWhiteSpace(_localSaveSubfolder) ? root : Path.Combine(root, _localSaveSubfolder.Trim());
            }
        }

        public string LocalSaveFilePath => Path.GetFullPath(Path.Combine(LocalSaveDirectory, SaveFileName));
        public string CloudFileName => ResolveCloudPrefix() + SaveFileName.ToLowerInvariant();
        public bool IsolateSpacewarAppId { get => _isolateSpacewarAppId; set => _isolateSpacewarAppId = value; }
        public SteamCloudConflictPolicy DefaultConflictPolicy { get => _defaultConflictPolicy; set => _defaultConflictPolicy = value; }

        private string _customLocalSaveDirectory;
        private int _mainThreadId;
        private volatile bool _isDisabled;
        private volatile bool _isQuitting;
        private CancellationTokenSource _shutdownCts;

#if !DISABLESTEAMWORKS
        private SynchronizationContext _unitySyncContext;
        private readonly SemaphoreSlim _operationGate = new(1, 1);
#endif

        private bool IsInactive => _isQuitting || _isDisabled;

        /// <summary>GameManager가 없는 단독 씬에서도 경고 없이 싱글톤 인스턴스를 보장한다.</summary>
        public static SteamCloudSaveManager EnsureCreated()
        {
            if (_activeInstance != null) return _activeInstance;
            SteamCloudSaveManager existing = FindFirstObjectByType<SteamCloudSaveManager>();
            return existing != null ? existing : new GameObject(nameof(SteamCloudSaveManager)).AddComponent<SteamCloudSaveManager>();
        }

        protected override void Awake()
        {
            base.Awake();
            if (Instance != this) return;

            _activeInstance = this;
            _isDisabled = false;
            _isQuitting = false;
            EnsureRuntimeReady();
            SteamBootstrap.OnBeforeSteamShutdown -= HandleBeforeSteamShutdown;
            SteamBootstrap.OnBeforeSteamShutdown += HandleBeforeSteamShutdown;
        }

        private void OnEnable()
        {
            if (_activeInstance != this || _isQuitting) return;
            _isDisabled = false;
            EnsureRuntimeReady();
            SteamBootstrap.OnBeforeSteamShutdown -= HandleBeforeSteamShutdown;
            SteamBootstrap.OnBeforeSteamShutdown += HandleBeforeSteamShutdown;
        }

        private void EnsureRuntimeReady()
        {
            if (_mainThreadId == 0) _mainThreadId = Environment.CurrentManagedThreadId;
#if !DISABLESTEAMWORKS
            if (_unitySyncContext == null && Environment.CurrentManagedThreadId == _mainThreadId)
            {
                _unitySyncContext = SynchronizationContext.Current;
            }
#endif
            if (_shutdownCts == null || _shutdownCts.IsCancellationRequested)
            {
                DisposeShutdownCts();
                _shutdownCts = new CancellationTokenSource();
            }
        }

        private void OnDisable()
        {
            if (_activeInstance != this) return;
            _isDisabled = true;
            CleanupRuntime();
        }

        private void OnApplicationQuit()
        {
            if (_activeInstance != this) return;
            _isQuitting = true;
            CleanupRuntime();
        }

        /// <summary>단일 세이브 파일명을 변경한다(경로 구분자 불가, 소문자 권장).</summary>
        public void SetSaveFileName(string fileName)
        {
            if (!IsValidFileName(fileName)) throw new ArgumentException($"유효하지 않은 세이브 파일명입니다: {fileName}", nameof(fileName));
            _saveFileName = fileName.Trim();
        }

        /// <summary>로컬 세이브 디렉터리를 변경한다. null/빈 문자열이면 기본 경로로 복원한다.</summary>
        public void SetLocalSaveDirectory(string directoryPath)
        {
            if (string.IsNullOrWhiteSpace(directoryPath)) { _customLocalSaveDirectory = null; return; }
            try { _customLocalSaveDirectory = Path.GetFullPath(directoryPath.Trim()); }
            catch (Exception ex) { throw new ArgumentException($"유효하지 않은 디렉터리입니다: {directoryPath}", nameof(directoryPath), ex); }
        }

        public bool IsCloudAvailable(bool ensureInitialized = true) => CheckCloudAvailable(ensureInitialized).Status == SteamCloudSyncStatus.Success;

        public bool CloudFileExists(bool ensureInitialized = true)
        {
            if (CheckCloudAvailable(ensureInitialized).Status != SteamCloudSyncStatus.Success) return false;
#if !DISABLESTEAMWORKS
            try { return IsCloudFileActive(CloudFileName); }
            catch (Exception) { return false; }
#else
            return false;
#endif
        }

        /// <summary>로컬과 Steam Cloud 세이브의 현재 메타데이터 스냅샷을 조회한다.</summary>
        public SteamCloudFileSnapshot Inspect(bool compareContent = false)
        {
            var (status, _) = CheckCloudAvailable(true);
            if (status == SteamCloudSyncStatus.MainThreadRequired || IsInactive) return new SteamCloudFileSnapshot();

            bool cloudReady = status == SteamCloudSyncStatus.Success;
            string localPath = LocalSaveFilePath;
            string cloudFile = CloudFileName;
            SteamCloudFileSnapshot snapshot = BuildSnapshot(localPath, cloudFile, cloudReady);

            if (compareContent && snapshot.LocalExists && snapshot.CloudExists)
            {
                if (snapshot.LocalSizeBytes != snapshot.CloudSizeBytes)
                {
                    snapshot.IsContentIdentical = false;
                }
#if !DISABLESTEAMWORKS
                else if (cloudReady)
                {
                    IoResult local = ReadLocalBytes(localPath);
                    IoResult cloud = local.Ok ? ReadCloudBytesSync(cloudFile, snapshot.CloudSizeBytes) : default;
                    if (local.Ok && cloud.Ok) snapshot.IsContentIdentical = local.Data.AsSpan().SequenceEqual(cloud.Data);
                }
#endif
            }

            return snapshot;
        }

        public SteamCloudSyncResult Upload() => RunSync((local, cloud) => UploadCoreSync(local, cloud, null, null));
        public SteamCloudSyncResult Download() => RunSync((local, cloud) => DownloadCoreSync(local, cloud, null));
        public SteamCloudSyncResult Sync(SteamCloudSyncOptions options = null) => RunSync((local, cloud) => SyncCoreSync(local, cloud, ResolveOptions(options)));

        public SteamCloudSyncResult ResolveConflict(SteamCloudConflictChoice choice) => choice switch
        {
            SteamCloudConflictChoice.UseLocal => Upload(),
            SteamCloudConflictChoice.UseCloud => Download(),
            SteamCloudConflictChoice.Skip => SteamCloudSyncResult.Ok(SteamCloudSyncAction.Skipped, "충돌 해결을 건너뛰었습니다."),
            _ => SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Conflict, "충돌 해결이 보류되었습니다.", SteamCloudSyncAction.ConflictPending),
        };

        /// <summary>
        /// 로컬 및/또는 Steam Cloud 세이브 파일을 삭제한다.
        /// 오프라인에서 로컬만 삭제된 경우 추후 온라인 Sync 시 클라우드 파일이 복구될 수 있다.
        /// </summary>
        public SteamCloudSyncResult Delete(bool deleteLocal = true, bool deleteCloud = true)
        {
            if (IsInactive) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Canceled, "매니저가 종료되었습니다.");
            if (!deleteLocal && !deleteCloud) return SteamCloudSyncResult.Ok(SteamCloudSyncAction.Skipped, "삭제 대상이 없습니다.");

            bool needsMainThread = deleteCloud || string.IsNullOrWhiteSpace(_customLocalSaveDirectory);
            if (needsMainThread && !IsOnMainThread()) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.MainThreadRequired, "Unity 메인 스레드에서만 호출할 수 있습니다.");

            var (cloudStatus, cloudMsg) = deleteCloud ? CheckCloudAvailable(true) : (SteamCloudSyncStatus.Success, string.Empty);
            bool deletedAny = false;

            if (deleteLocal)
            {
                try
                {
                    string localPath = LocalSaveFilePath;
                    if (File.Exists(localPath)) { File.Delete(localPath); deletedAny = true; }
                }
                catch (Exception ex) { return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.IoError, $"로컬 파일 삭제 실패: {ex.Message}"); }
            }

            SteamCloudSyncAction partial = deletedAny ? SteamCloudSyncAction.Deleted : SteamCloudSyncAction.None;
            if (!deleteCloud) return SteamCloudSyncResult.Ok(deletedAny ? SteamCloudSyncAction.Deleted : SteamCloudSyncAction.Skipped, deletedAny ? "로컬 세이브를 삭제했습니다." : "삭제할 로컬 세이브가 없습니다.");
            if (cloudStatus != SteamCloudSyncStatus.Success) return SteamCloudSyncResult.Fail(cloudStatus, deletedAny ? $"로컬 삭제 완료, 클라우드 삭제 생략: {cloudMsg}" : cloudMsg, partial);

#if !DISABLESTEAMWORKS
            try
            {
                string cloudFile = CloudFileName;
                if (SteamRemoteStorage.FileExists(cloudFile))
                {
                    if (!SteamRemoteStorage.FileDelete(cloudFile)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.IoError, "SteamRemoteStorage.FileDelete 실패.", partial);
                    deletedAny = true;
                }

                return SteamCloudSyncResult.Ok(deletedAny ? SteamCloudSyncAction.Deleted : SteamCloudSyncAction.Skipped, deletedAny ? "세이브 파일 삭제를 완료했습니다." : "삭제할 세이브 파일이 없습니다.");
            }
            catch (Exception ex) { return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.IoError, $"Steam Cloud 삭제 오류: {ex.Message}", partial); }
#else
            return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Unavailable, "DISABLESTEAMWORKS 상태입니다.", partial);
#endif
        }

        public Task<SteamCloudSyncResult> UploadAsync(CancellationToken ct = default) =>
            RunAsync(ct, (local, cloud) => UploadCoreAsync(local, cloud, null, null, ct));

        public Task<SteamCloudSyncResult> DownloadAsync(CancellationToken ct = default) =>
            RunAsync(ct, (local, cloud) => DownloadCoreAsync(local, cloud, null, ct));

        public Task<SteamCloudSyncResult> SyncAsync(CancellationToken ct) => SyncAsync(null, ct);

        public Task<SteamCloudSyncResult> SyncAsync(SteamCloudSyncOptions options = null, CancellationToken ct = default) =>
            RunAsync(ct, (local, cloud) => SyncCoreAsync(local, cloud, ResolveOptions(options), ct));

        public Task<SteamCloudSyncResult> ResolveConflictAsync(SteamCloudConflictChoice choice, CancellationToken ct = default) => choice switch
        {
            SteamCloudConflictChoice.UseLocal => UploadAsync(ct),
            SteamCloudConflictChoice.UseCloud => DownloadAsync(ct),
            _ => Task.FromResult(ResolveConflict(choice)),
        };

        private SteamCloudSyncResult RunSync(Func<string, string, SteamCloudSyncResult> work)
        {
            var (status, msg) = CheckCloudAvailable(true);
            return status != SteamCloudSyncStatus.Success ? SteamCloudSyncResult.Fail(status, msg) : work(LocalSaveFilePath, CloudFileName);
        }

        private Task<SteamCloudSyncResult> RunAsync(CancellationToken ct, Func<string, string, Task<SteamCloudSyncResult>> work)
        {
            var (status, msg) = CheckCloudAvailable(true);
            if (status != SteamCloudSyncStatus.Success) return Task.FromResult(SteamCloudSyncResult.Fail(status, msg));
#if !DISABLESTEAMWORKS
            return RunSerializedAsync(ct, () => work(LocalSaveFilePath, CloudFileName));
#else
            return Task.FromResult(SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Unavailable, "DISABLESTEAMWORKS 상태입니다."));
#endif
        }

        private SteamCloudSyncResult UploadCoreSync(string localPath, string cloudFile, byte[] preloaded, DateTime? capturedWriteTime)
        {
#if !DISABLESTEAMWORKS
            DateTime? writeTimeBefore = capturedWriteTime ?? TryGetLocalWriteTimeUtc(localPath);
            byte[] data = preloaded;
            if (data == null)
            {
                IoResult read = ReadLocalBytes(localPath);
                if (!read.Ok) return SteamCloudSyncResult.Fail(read.Status, read.Message);
                data = read.Data;
            }

            try
            {
                byte[] buffer = data.Length > 0 ? data : EmptyWriteDummyBuffer;
                if (!SteamRemoteStorage.FileWrite(cloudFile, buffer, data.Length)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.IoError, "SteamRemoteStorage.FileWrite 실패.");
                return FinalizeUpload(localPath, cloudFile, writeTimeBefore);
            }
            catch (Exception ex) { return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.IoError, $"Steam Cloud 업로드 오류: {ex.Message}"); }
#else
            return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Unavailable, "DISABLESTEAMWORKS 상태입니다.");
#endif
        }

        private SteamCloudSyncResult DownloadCoreSync(string localPath, string cloudFile, byte[] preloaded)
        {
#if !DISABLESTEAMWORKS
            try
            {
                if (!IsCloudFileActive(cloudFile)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.FileNotFound, "Steam Cloud에 세이브 파일이 없습니다.");
                long cloudTs = SteamRemoteStorage.GetFileTimestamp(cloudFile);
                byte[] data = preloaded;
                if (data == null)
                {
                    IoResult read = ReadCloudBytesSync(cloudFile, SteamRemoteStorage.GetFileSize(cloudFile));
                    if (!read.Ok) return SteamCloudSyncResult.Fail(read.Status, read.Message);
                    data = read.Data;
                }

                return FinalizeDownload(localPath, cloudFile, data, cloudTs);
            }
            catch (Exception ex) { return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.IoError, $"Steam Cloud 다운로드 오류: {ex.Message}"); }
#else
            return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Unavailable, "DISABLESTEAMWORKS 상태입니다.");
#endif
        }

        private SteamCloudSyncResult SyncCoreSync(string localPath, string cloudFile, SteamCloudSyncOptions options)
        {
#if !DISABLESTEAMWORKS
            SteamCloudFileSnapshot snapshot = BuildSnapshot(localPath, cloudFile, true);
            if (!snapshot.LocalExists && !snapshot.CloudExists) return SteamCloudSyncResult.Ok(SteamCloudSyncAction.Skipped, "로컬과 클라우드 모두 세이브 파일이 없습니다.", snapshot);
            if (snapshot.LocalExists && !snapshot.CloudExists) return UploadCoreSync(localPath, cloudFile, null, null);
            if (!snapshot.LocalExists && snapshot.CloudExists) return DownloadCoreSync(localPath, cloudFile, null);

            byte[] localBytes = null;
            byte[] cloudBytes = null;
            DateTime? capturedWriteTime = null;

            if (snapshot.LocalSizeBytes != snapshot.CloudSizeBytes)
            {
                snapshot.IsContentIdentical = false;
            }
            else
            {
                capturedWriteTime = TryGetLocalWriteTimeUtc(localPath);
                IoResult local = ReadLocalBytes(localPath);
                if (!local.Ok) return SteamCloudSyncResult.Fail(local.Status, local.Message, snapshot: snapshot);
                IoResult cloud = ReadCloudBytesSync(cloudFile, snapshot.CloudSizeBytes);
                if (!cloud.Ok) return SteamCloudSyncResult.Fail(cloud.Status, cloud.Message, snapshot: snapshot);

                localBytes = local.Data;
                cloudBytes = cloud.Data;
                snapshot.IsContentIdentical = localBytes.AsSpan().SequenceEqual(cloudBytes);
                if (snapshot.IsContentIdentical == true)
                {
                    AlignLocalTimestampToCloud(localPath, snapshot, capturedWriteTime);
                    return SteamCloudSyncResult.Ok(SteamCloudSyncAction.UpToDate, "로컬과 클라우드 내용이 동일합니다.", snapshot);
                }
            }

            SyncDecision decision = TryDecideDirect(snapshot, options, out SyncDecision direct) ? direct : ResolveSyncCallback(snapshot, options);
            return decision switch
            {
                SyncDecision.Upload => UploadCoreSync(localPath, cloudFile, localBytes, capturedWriteTime),
                SyncDecision.Download => DownloadCoreSync(localPath, cloudFile, cloudBytes),
                SyncDecision.Skip => SteamCloudSyncResult.Ok(SteamCloudSyncAction.Skipped, "충돌 해결을 건너뛰었습니다.", snapshot),
                _ => SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Conflict, "로컬과 클라우드가 충돌하여 선택이 필요합니다.", SteamCloudSyncAction.ConflictPending, snapshot),
            };
#else
            return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Unavailable, "DISABLESTEAMWORKS 상태입니다.");
#endif
        }

#if !DISABLESTEAMWORKS
        private enum SyncDecision { Upload, Download, Skip, Conflict }

        private readonly struct IoResult
        {
            public readonly SteamCloudSyncStatus Status;
            public readonly byte[] Data;
            public readonly string Message;
            public bool Ok => Status == SteamCloudSyncStatus.Success;
            public IoResult(SteamCloudSyncStatus status, string message, byte[] data = null) { Status = status; Message = message ?? string.Empty; Data = data; }
        }

        private async Task<SteamCloudSyncResult> RunSerializedAsync(CancellationToken ct, Func<Task<SteamCloudSyncResult>> work)
        {
            CancellationToken shutdownToken = GetShutdownToken();
            if (IsCanceled(ct, shutdownToken)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Canceled, "작업이 취소되었습니다.");

            bool acquired = false;
            try
            {
                using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdownToken);
                await _operationGate.WaitAsync(waitCts.Token);
                acquired = true;

                await SwitchToMainThreadIfNeeded();
                if (IsCanceled(ct, shutdownToken)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Canceled, "작업이 취소되었습니다.");
                if (!IsOnMainThread()) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.MainThreadRequired, "Unity 메인 스레드에서만 호출할 수 있습니다.");
                if (!SteamBootstrap.IsInitialized) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Unavailable, "Steam이 종료되었습니다.");

                return await work();
            }
            catch (OperationCanceledException) { return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Canceled, "작업이 취소되었습니다."); }
            finally { if (acquired) _operationGate.Release(); }
        }

        private async Task<SteamCloudSyncResult> UploadCoreAsync(string localPath, string cloudFile, byte[] preloaded, DateTime? capturedWriteTime, CancellationToken ct)
        {
            CancellationToken shutdownToken = GetShutdownToken();
            if (IsCanceled(ct, shutdownToken)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Canceled, "업로드가 취소되었습니다.");
            if (!IsOnMainThread()) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.MainThreadRequired, "Unity 메인 스레드에서만 호출할 수 있습니다.");

            DateTime? writeTimeBefore = capturedWriteTime ?? TryGetLocalWriteTimeUtc(localPath);
            byte[] data = preloaded;
            if (data == null)
            {
                IoResult read = ReadLocalBytes(localPath);
                if (!read.Ok) return SteamCloudSyncResult.Fail(read.Status, read.Message);
                data = read.Data;
            }

            // FileWriteAsync는 0바이트일 때 Invalid를 반환하므로 동기 FileWrite로 폴백한다
            if (data.Length == 0) return UploadCoreSync(localPath, cloudFile, data, writeTimeBefore);

            IoResult write = await WriteCloudBytesAsync(cloudFile, data, ct);
            if (!write.Ok) return SteamCloudSyncResult.Fail(write.Status, write.Message);
            return FinalizeUpload(localPath, cloudFile, writeTimeBefore);
        }

        private async Task<SteamCloudSyncResult> DownloadCoreAsync(string localPath, string cloudFile, byte[] preloaded, CancellationToken ct)
        {
            CancellationToken shutdownToken = GetShutdownToken();
            if (IsCanceled(ct, shutdownToken)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Canceled, "다운로드가 취소되었습니다.");
            if (!IsOnMainThread()) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.MainThreadRequired, "Unity 메인 스레드에서만 호출할 수 있습니다.");

            try
            {
                if (!IsCloudFileActive(cloudFile)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.FileNotFound, "Steam Cloud에 세이브 파일이 없습니다.");
                long cloudTs = SteamRemoteStorage.GetFileTimestamp(cloudFile);
                byte[] data = preloaded;
                if (data == null)
                {
                    IoResult read = await ReadCloudBytesAsync(cloudFile, SteamRemoteStorage.GetFileSize(cloudFile), ct);
                    if (!read.Ok) return SteamCloudSyncResult.Fail(read.Status, read.Message);
                    data = read.Data;
                }

                return FinalizeDownload(localPath, cloudFile, data, cloudTs);
            }
            catch (Exception ex) { return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.IoError, $"비동기 다운로드 오류: {ex.Message}"); }
        }

        private async Task<SteamCloudSyncResult> SyncCoreAsync(string localPath, string cloudFile, SteamCloudSyncOptions options, CancellationToken ct)
        {
            CancellationToken shutdownToken = GetShutdownToken();
            if (IsCanceled(ct, shutdownToken)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Canceled, "동기화가 취소되었습니다.");
            if (!IsOnMainThread()) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.MainThreadRequired, "Unity 메인 스레드에서만 호출할 수 있습니다.");

            SteamCloudFileSnapshot snapshot = BuildSnapshot(localPath, cloudFile, true);
            if (!snapshot.LocalExists && !snapshot.CloudExists) return SteamCloudSyncResult.Ok(SteamCloudSyncAction.Skipped, "로컬과 클라우드 모두 세이브 파일이 없습니다.", snapshot);
            if (snapshot.LocalExists && !snapshot.CloudExists) return await UploadCoreAsync(localPath, cloudFile, null, null, ct);
            if (!snapshot.LocalExists && snapshot.CloudExists) return await DownloadCoreAsync(localPath, cloudFile, null, ct);

            byte[] localBytes = null;
            byte[] cloudBytes = null;
            DateTime? capturedWriteTime = null;

            if (snapshot.LocalSizeBytes != snapshot.CloudSizeBytes)
            {
                snapshot.IsContentIdentical = false;
            }
            else
            {
                capturedWriteTime = TryGetLocalWriteTimeUtc(localPath);
                IoResult local = ReadLocalBytes(localPath);
                if (!local.Ok) return SteamCloudSyncResult.Fail(local.Status, local.Message, snapshot: snapshot);
                IoResult cloud = await ReadCloudBytesAsync(cloudFile, snapshot.CloudSizeBytes, ct);
                if (!cloud.Ok) return SteamCloudSyncResult.Fail(cloud.Status, cloud.Message, snapshot: snapshot);

                localBytes = local.Data;
                cloudBytes = cloud.Data;
                snapshot.IsContentIdentical = localBytes.AsSpan().SequenceEqual(cloudBytes);
                if (snapshot.IsContentIdentical == true)
                {
                    AlignLocalTimestampToCloud(localPath, snapshot, capturedWriteTime);
                    return SteamCloudSyncResult.Ok(SteamCloudSyncAction.UpToDate, "로컬과 클라우드 내용이 동일합니다.", snapshot);
                }
            }

            if (!TryDecideDirect(snapshot, options, out SyncDecision decision))
            {
                try
                {
                    using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdownToken);
                    decision = await ResolveAsyncCallback(snapshot, options, linkedCts.Token);
                }
                catch (OperationCanceledException) { return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Canceled, "충돌 해결 대기가 취소되었습니다.", snapshot: snapshot); }
                catch (Exception ex) { return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Conflict, $"충돌 콜백 예외로 보류됨: {ex.Message}", SteamCloudSyncAction.ConflictPending, snapshot); }
            }

            await SwitchToMainThreadIfNeeded();
            if (IsCanceled(ct, shutdownToken)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Canceled, "동기화가 취소되었습니다.", snapshot: snapshot);

            if (decision == SyncDecision.Upload || decision == SyncDecision.Download)
            {
                if (!IsOnMainThread()) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.MainThreadRequired, "메인 스레드 복귀 실패.", snapshot: snapshot);
                if (!SteamBootstrap.IsInitialized) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Unavailable, "Steam이 종료되었습니다.", snapshot: snapshot);
            }

            return decision switch
            {
                SyncDecision.Upload => await UploadCoreAsync(localPath, cloudFile, localBytes, capturedWriteTime, ct),
                SyncDecision.Download => await DownloadCoreAsync(localPath, cloudFile, cloudBytes, ct),
                SyncDecision.Skip => SteamCloudSyncResult.Ok(SteamCloudSyncAction.Skipped, "충돌 해결을 건너뛰었습니다.", snapshot),
                _ => SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Conflict, "로컬과 클라우드가 충돌하여 선택이 필요합니다.", SteamCloudSyncAction.ConflictPending, snapshot),
            };
        }

        private async Task<IoResult> WriteCloudBytesAsync(string cloudFile, byte[] data, CancellationToken ct)
        {
            CancellationToken shutdownToken = GetShutdownToken();
            try
            {
                TaskCompletionSource<IoResult> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
                using CallResult<RemoteStorageFileWriteAsyncComplete_t> callResult =
                    CallResult<RemoteStorageFileWriteAsyncComplete_t>.Create((result, ioFailure) =>
                    {
                        if (ioFailure) { tcs.TrySetResult(new IoResult(SteamCloudSyncStatus.IoError, "Steam FileWriteAsync IO 오류.")); return; }
                        tcs.TrySetResult(result.m_eResult == EResult.k_EResultOK
                            ? new IoResult(SteamCloudSyncStatus.Success, string.Empty)
                            : new IoResult(MapEResult(result.m_eResult), $"Steam FileWriteAsync 실패: {result.m_eResult}"));
                    });

                SteamAPICall_t apiCall = SteamRemoteStorage.FileWriteAsync(cloudFile, data, (uint)data.Length);
                if (apiCall == SteamAPICall_t.Invalid) return new IoResult(SteamCloudSyncStatus.IoError, "Steam FileWriteAsync가 Invalid 핸들을 반환했습니다.");

                callResult.Set(apiCall);
                IoResult outcome = await WaitWithTimeoutAsync(tcs.Task, ct);
                await SwitchToMainThreadIfNeeded();
                return IsCanceled(ct, shutdownToken) ? new IoResult(SteamCloudSyncStatus.Canceled, "업로드가 취소되었습니다.") : outcome;
            }
            catch (OperationCanceledException) { return new IoResult(SteamCloudSyncStatus.Canceled, "업로드가 취소되었습니다."); }
            catch (TimeoutException ex) { return new IoResult(SteamCloudSyncStatus.Timeout, ex.Message); }
            catch (Exception ex) { return new IoResult(SteamCloudSyncStatus.IoError, $"비동기 업로드 오류: {ex.Message}"); }
        }

        private async Task<IoResult> ReadCloudBytesAsync(string cloudFile, int expectedSize, CancellationToken ct)
        {
            CancellationToken shutdownToken = GetShutdownToken();
            if (IsCanceled(ct, shutdownToken)) return new IoResult(SteamCloudSyncStatus.Canceled, "읽기가 취소되었습니다.");
            if (!IsOnMainThread()) return new IoResult(SteamCloudSyncStatus.MainThreadRequired, "메인 스레드에서만 호출할 수 있습니다.");
            if (expectedSize < 0 || expectedSize > MaxCloudFileSizeBytes) return new IoResult(SteamCloudSyncStatus.IoError, $"유효하지 않은 파일 크기: {expectedSize}");
            if (expectedSize == 0) return new IoResult(SteamCloudSyncStatus.Success, string.Empty, Array.Empty<byte>());

            TaskCompletionSource<IoResult> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            // FileReadAsyncComplete는 RunCallbacks()의 Unity 메인 스레드 콜백 안에서 즉시 호출한다
            using CallResult<RemoteStorageFileReadAsyncComplete_t> callResult =
                CallResult<RemoteStorageFileReadAsyncComplete_t>.Create((result, ioFailure) =>
                {
                    if (ioFailure) { tcs.TrySetResult(new IoResult(SteamCloudSyncStatus.IoError, "Steam FileReadAsync IO 오류.")); return; }
                    if (result.m_eResult != EResult.k_EResultOK) { tcs.TrySetResult(new IoResult(MapEResult(result.m_eResult), $"Steam FileReadAsync 실패: {result.m_eResult}")); return; }

                    int currentSize = SteamRemoteStorage.GetFileSize(cloudFile);
                    if (currentSize != expectedSize || result.m_cubRead != (uint)expectedSize)
                    {
                        tcs.TrySetResult(new IoResult(SteamCloudSyncStatus.IoError, $"FileReadAsync 크기 불일치(예상={expectedSize}, 현재={currentSize}, 수신={result.m_cubRead})."));
                        return;
                    }

                    byte[] buffer = new byte[result.m_cubRead];
                    try
                    {
                        bool ok = SteamRemoteStorage.FileReadAsyncComplete(result.m_hFileReadAsync, buffer, result.m_cubRead);
                        tcs.TrySetResult(ok ? new IoResult(SteamCloudSyncStatus.Success, string.Empty, buffer) : new IoResult(SteamCloudSyncStatus.IoError, "FileReadAsyncComplete 실패."));
                    }
                    catch (Exception ex) { tcs.TrySetResult(new IoResult(SteamCloudSyncStatus.IoError, $"FileReadAsyncComplete 예외: {ex.Message}")); }
                });

            SteamAPICall_t apiCall = SteamRemoteStorage.FileReadAsync(cloudFile, 0, (uint)expectedSize);
            if (apiCall == SteamAPICall_t.Invalid) return new IoResult(SteamCloudSyncStatus.IoError, "Steam FileReadAsync가 Invalid 핸들을 반환했습니다.");

            callResult.Set(apiCall);

            try
            {
                IoResult outcome = await WaitWithTimeoutAsync(tcs.Task, ct);
                await SwitchToMainThreadIfNeeded();
                return IsCanceled(ct, shutdownToken) ? new IoResult(SteamCloudSyncStatus.Canceled, "읽기가 취소되었습니다.") : outcome;
            }
            catch (OperationCanceledException) { return new IoResult(SteamCloudSyncStatus.Canceled, "읽기가 취소되었습니다."); }
            catch (TimeoutException ex) { return new IoResult(SteamCloudSyncStatus.Timeout, ex.Message); }
        }

        private SteamCloudSyncResult FinalizeUpload(string localPath, string cloudFile, DateTime? writeTimeBefore)
        {
            if (IsInactive || !IsOnMainThread() || !SteamBootstrap.IsInitialized) return SteamCloudSyncResult.Ok(SteamCloudSyncAction.Uploaded, "Steam Cloud에 업로드했습니다.");

            TrySetLocalTimestampIfUnchanged(localPath, SteamRemoteStorage.GetFileTimestamp(cloudFile), writeTimeBefore);
            SteamCloudFileSnapshot snapshot = BuildSnapshot(localPath, cloudFile, true);
            snapshot.IsContentIdentical = true;
            return SteamCloudSyncResult.Ok(SteamCloudSyncAction.Uploaded, "Steam Cloud에 업로드했습니다.", snapshot);
        }

        private SteamCloudSyncResult FinalizeDownload(string localPath, string cloudFile, byte[] data, long cloudTs)
        {
            DateTime? alignUtc = cloudTs > 0 ? DateTimeOffset.FromUnixTimeSeconds(cloudTs).UtcDateTime : (DateTime?)null;
            if (!TryWriteLocalAtomic(localPath, data, alignUtc, out string writeErr)) return SteamCloudSyncResult.Fail(SteamCloudSyncStatus.IoError, writeErr);

            SteamCloudFileSnapshot snapshot = BuildSnapshot(localPath, cloudFile, !IsInactive && IsOnMainThread() && SteamBootstrap.IsInitialized);
            snapshot.IsContentIdentical = true;
            return SteamCloudSyncResult.Ok(SteamCloudSyncAction.Downloaded, "Steam Cloud에서 다운로드했습니다.", snapshot);
        }

        private static bool TryDecideDirect(SteamCloudFileSnapshot snapshot, SteamCloudSyncOptions options, out SyncDecision decision)
        {
            switch (options.ConflictPolicy)
            {
                case SteamCloudConflictPolicy.LocalWins: decision = SyncDecision.Upload; return true;
                case SteamCloudConflictPolicy.CloudWins: decision = SyncDecision.Download; return true;
                case SteamCloudConflictPolicy.Ask: decision = SyncDecision.Conflict; return false;
                default: // NewestWins (내용 상이 시 UTC 초 비교, 동률이면 콜백/Conflict)
                    long localUnix = snapshot.LocalTimestampUtc?.ToUnixTimeSeconds() ?? 0;
                    long cloudUnix = snapshot.CloudTimestampUtc?.ToUnixTimeSeconds() ?? 0;
                    if (localUnix > cloudUnix) { decision = SyncDecision.Upload; return true; }
                    if (localUnix < cloudUnix) { decision = SyncDecision.Download; return true; }
                    decision = SyncDecision.Conflict;
                    return false;
            }
        }

        private static SyncDecision ResolveSyncCallback(SteamCloudFileSnapshot snapshot, SteamCloudSyncOptions options)
        {
            SteamCloudConflictChoice choice = SteamCloudConflictChoice.Defer;
            if (options.ConflictResolver != null)
            {
                try { choice = options.ConflictResolver(snapshot); }
                catch (Exception ex) { Debug.LogWarning($"[SteamCloudSaveManager] 충돌 콜백 예외: {ex.Message}"); }
            }

            return MapChoice(choice);
        }

        private static async Task<SyncDecision> ResolveAsyncCallback(SteamCloudFileSnapshot snapshot, SteamCloudSyncOptions options, CancellationToken ct)
        {
            SteamCloudConflictChoice choice = options.AsyncConflictResolver != null
                ? await options.AsyncConflictResolver(snapshot, ct)
                : options.ConflictResolver != null ? options.ConflictResolver(snapshot) : SteamCloudConflictChoice.Defer;
            return MapChoice(choice);
        }

        private static SyncDecision MapChoice(SteamCloudConflictChoice choice) => choice switch
        {
            SteamCloudConflictChoice.UseLocal => SyncDecision.Upload,
            SteamCloudConflictChoice.UseCloud => SyncDecision.Download,
            SteamCloudConflictChoice.Skip => SyncDecision.Skip,
            _ => SyncDecision.Conflict,
        };
#else
        private Task<SteamCloudSyncResult> UploadCoreAsync(string l, string c, byte[] p, DateTime? w, CancellationToken ct) =>
            Task.FromResult(SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Unavailable, "DISABLESTEAMWORKS 상태입니다."));
        private Task<SteamCloudSyncResult> DownloadCoreAsync(string l, string c, byte[] p, CancellationToken ct) =>
            Task.FromResult(SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Unavailable, "DISABLESTEAMWORKS 상태입니다."));
        private Task<SteamCloudSyncResult> SyncCoreAsync(string l, string c, SteamCloudSyncOptions o, CancellationToken ct) =>
            Task.FromResult(SteamCloudSyncResult.Fail(SteamCloudSyncStatus.Unavailable, "DISABLESTEAMWORKS 상태입니다."));
#endif

        private (SteamCloudSyncStatus Status, string Message) CheckCloudAvailable(bool ensureInitialized)
        {
            if (IsInactive) return (SteamCloudSyncStatus.Canceled, "SteamCloudSaveManager가 비활성화되었거나 종료되었습니다.");
#if !DISABLESTEAMWORKS
            if (!IsOnMainThread()) return (SteamCloudSyncStatus.MainThreadRequired, "Steam Cloud API는 Unity 메인 스레드에서만 호출할 수 있습니다.");
            bool init = ensureInitialized ? SteamBootstrap.EnsureInitialized() : SteamBootstrap.IsInitialized;
            if (!init) return (SteamCloudSyncStatus.Unavailable, "Steam이 초기화되지 않았습니다(Steam 미실행 또는 초기화 실패).");

            EnsureRuntimeReady();

            try
            {
                if (!SteamRemoteStorage.IsCloudEnabledForAccount()) return (SteamCloudSyncStatus.Unavailable, "Steam 계정 설정에서 Steam Cloud가 비활성화되어 있습니다.");
                if (!SteamRemoteStorage.IsCloudEnabledForApp()) return (SteamCloudSyncStatus.Unavailable, "현재 게임 설정에서 Steam Cloud가 비활성화되어 있습니다.");
                return (SteamCloudSyncStatus.Success, string.Empty);
            }
            catch (Exception ex) { return (SteamCloudSyncStatus.Unavailable, $"Steam Cloud 상태 확인 오류: {ex.Message}"); }
#else
            return (SteamCloudSyncStatus.Unavailable, "DISABLESTEAMWORKS가 정의되어 Steam Cloud가 비활성화되어 있습니다.");
#endif
        }

        private SteamCloudFileSnapshot BuildSnapshot(string localPath, string cloudFile, bool canQueryCloud)
        {
            SteamCloudFileSnapshot snapshot = new();
            try
            {
                if (File.Exists(localPath))
                {
                    FileInfo info = new(localPath);
                    snapshot.LocalExists = true;
                    snapshot.LocalSizeBytes = info.Length;
                    snapshot.LocalTimestampUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero);
                }
            }
            catch (Exception ex) { Debug.LogWarning($"[SteamCloudSaveManager] 로컬 파일 정보 조회 실패: {ex.Message}"); }

#if !DISABLESTEAMWORKS
            if (canQueryCloud && IsOnMainThread() && SteamBootstrap.IsInitialized)
            {
                try
                {
                    if (IsCloudFileActive(cloudFile))
                    {
                        snapshot.CloudExists = true;
                        snapshot.CloudSizeBytes = SteamRemoteStorage.GetFileSize(cloudFile);
                        snapshot.CloudTimestampUtc = DateTimeOffset.FromUnixTimeSeconds(Math.Max(0L, SteamRemoteStorage.GetFileTimestamp(cloudFile)));
                    }
                }
                catch (Exception ex) { Debug.LogWarning($"[SteamCloudSaveManager] 클라우드 정보 조회 실패: {ex.Message}"); }
            }
#endif
            return snapshot;
        }

        private string ResolveCloudPrefix()
        {
#if !DISABLESTEAMWORKS
            if (_isolateSpacewarAppId && SteamBootstrap.IsInitialized && IsOnMainThread())
            {
                try { if (SteamUtils.GetAppID().m_AppId == SpacewarAppId) return DefaultSpacewarCloudPrefix + "/"; }
                catch (Exception) { }
            }
#endif
            return string.Empty;
        }

        private static bool IsValidFileName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string t = raw.Trim();
            if (t == "." || t == ".." || t.Contains("/") || t.Contains("\\") || t.Contains(":")) return false;
            return t.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && string.Equals(Path.GetFileName(t), t, StringComparison.Ordinal);
        }

        private SteamCloudSyncOptions ResolveOptions(SteamCloudSyncOptions options) =>
            options ?? new SteamCloudSyncOptions { ConflictPolicy = _defaultConflictPolicy };

        private bool IsOnMainThread() => _mainThreadId == 0 || Environment.CurrentManagedThreadId == _mainThreadId;
        private void HandleBeforeSteamShutdown() => CancelShutdownToken();

        private void CleanupRuntime()
        {
            SteamBootstrap.OnBeforeSteamShutdown -= HandleBeforeSteamShutdown;
            CancelShutdownToken();
            DisposeShutdownCts();
        }

        private void CancelShutdownToken()
        {
            try { if (_shutdownCts != null && !_shutdownCts.IsCancellationRequested) _shutdownCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private void DisposeShutdownCts()
        {
            if (_shutdownCts == null) return;
            try { _shutdownCts.Dispose(); } catch (Exception) { }
            _shutdownCts = null;
        }

#if !DISABLESTEAMWORKS
        private bool IsCanceled(CancellationToken ct, CancellationToken shutdownToken) =>
            IsInactive || ct.IsCancellationRequested || shutdownToken.IsCancellationRequested;

        private CancellationToken GetShutdownToken()
        {
            if (IsInactive) return new CancellationToken(canceled: true);
            _shutdownCts ??= new CancellationTokenSource();
            return _shutdownCts.Token;
        }

        private static bool IsCloudFileActive(string cloudFile) =>
            SteamRemoteStorage.FileExists(cloudFile) && SteamRemoteStorage.FilePersisted(cloudFile);

        private static DateTime? TryGetLocalWriteTimeUtc(string path)
        {
            try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : (DateTime?)null; }
            catch (Exception) { return null; }
        }

        private static void TrySetLocalTimestampIfUnchanged(string path, long cloudTsUnix, DateTime? expectedWriteTimeUtc)
        {
            if (cloudTsUnix <= 0 || !File.Exists(path)) return;
            try
            {
                if (expectedWriteTimeUtc.HasValue)
                {
                    DateTime? current = TryGetLocalWriteTimeUtc(path);
                    if (!current.HasValue || current.Value != expectedWriteTimeUtc.Value) return;
                }

                File.SetLastWriteTimeUtc(path, DateTimeOffset.FromUnixTimeSeconds(cloudTsUnix).UtcDateTime);
            }
            catch (Exception) { }
        }

        private static void AlignLocalTimestampToCloud(string path, SteamCloudFileSnapshot snapshot, DateTime? expectedWriteTimeUtc)
        {
            if (!snapshot.CloudTimestampUtc.HasValue) return;
            long cloudTs = snapshot.CloudTimestampUtc.Value.ToUnixTimeSeconds();
            if (cloudTs <= 0 || snapshot.LocalTimestampUtc?.ToUnixTimeSeconds() == cloudTs) return;

            TrySetLocalTimestampIfUnchanged(path, cloudTs, expectedWriteTimeUtc);
            DateTime? updated = TryGetLocalWriteTimeUtc(path);
            if (updated.HasValue) snapshot.LocalTimestampUtc = new DateTimeOffset(updated.Value, TimeSpan.Zero);
        }

        private static IoResult ReadLocalBytes(string path)
        {
            try
            {
                if (!File.Exists(path)) return new IoResult(SteamCloudSyncStatus.FileNotFound, $"로컬 세이브 파일이 없습니다: {path}");
                FileInfo info = new(path);
                if (info.Length > MaxCloudFileSizeBytes) return new IoResult(SteamCloudSyncStatus.IoError, $"파일 크기({info.Length} bytes)가 한도를 초과합니다.");
                return new IoResult(SteamCloudSyncStatus.Success, string.Empty, File.ReadAllBytes(path));
            }
            catch (Exception ex) { return new IoResult(SteamCloudSyncStatus.IoError, $"로컬 파일 읽기 실패: {ex.Message}"); }
        }

        private static IoResult ReadCloudBytesSync(string cloudFile, int size)
        {
            if (size < 0 || size > MaxCloudFileSizeBytes) return new IoResult(SteamCloudSyncStatus.IoError, $"유효하지 않은 클라우드 파일 크기: {size}");
            if (size == 0) return new IoResult(SteamCloudSyncStatus.Success, string.Empty, Array.Empty<byte>());

            try
            {
                byte[] buffer = new byte[size];
                int read = SteamRemoteStorage.FileRead(cloudFile, buffer, size);
                return read == size
                    ? new IoResult(SteamCloudSyncStatus.Success, string.Empty, buffer)
                    : new IoResult(SteamCloudSyncStatus.IoError, $"FileRead 크기 불일치(예상={size}, 읽음={read}).");
            }
            catch (Exception ex) { return new IoResult(SteamCloudSyncStatus.IoError, $"Steam Cloud 읽기 오류: {ex.Message}"); }
        }

        /// <summary>임시 파일(.tmp)에 기록 + 플러시 후 원자적으로 교체하여 크래시 시 세이브 손상을 방지한다.</summary>
        private static bool TryWriteLocalAtomic(string path, byte[] data, DateTime? alignWriteTimeUtc, out string error)
        {
            error = string.Empty;
            string tempPath = null;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                tempPath = $"{path}.{Guid.NewGuid().ToString("N").Substring(0, 8)}.tmp";
                using (FileStream fs = new(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    if (data != null && data.Length > 0) fs.Write(data, 0, data.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(path))
                {
                    try { File.Replace(tempPath, path, null, true); }
                    catch (PlatformNotSupportedException)
                    {
                        File.Copy(tempPath, path, true);
                        try { File.Delete(tempPath); } catch (Exception) { }
                    }
                }
                else
                {
                    File.Move(tempPath, path);
                }

                tempPath = null;
                if (alignWriteTimeUtc.HasValue) { try { File.SetLastWriteTimeUtc(path, alignWriteTimeUtc.Value); } catch (Exception) { } }
                return true;
            }
            catch (Exception ex) { error = $"로컬 파일 쓰기 실패: {ex.Message}"; return false; }
            finally { if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath)) { try { File.Delete(tempPath); } catch (Exception) { } } }
        }

        private static SteamCloudSyncStatus MapEResult(EResult result) => result switch
        {
            EResult.k_EResultOK => SteamCloudSyncStatus.Success,
            EResult.k_EResultFileNotFound => SteamCloudSyncStatus.FileNotFound,
            EResult.k_EResultTimeout => SteamCloudSyncStatus.Timeout,
            EResult.k_EResultCancelled => SteamCloudSyncStatus.Canceled,
            _ => SteamCloudSyncStatus.IoError,
        };

        private async Task<T> WaitWithTimeoutAsync<T>(Task<T> task, CancellationToken ct)
        {
            CancellationToken shutdownToken = GetShutdownToken();
            using CancellationTokenSource linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdownToken);
            linkedCts.CancelAfter(AsyncTimeoutMs);

            if (await Task.WhenAny(task, Task.Delay(Timeout.Infinite, linkedCts.Token)) != task)
            {
                ct.ThrowIfCancellationRequested();
                shutdownToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"Steam Cloud 요청 시간 초과 ({AsyncTimeoutMs}ms)");
            }

            return await task;
        }

        private MainThreadSwitchAwaitable SwitchToMainThreadIfNeeded() => new(this);

        /// <summary>워커 스레드에서 continuation을 UnitySynchronizationContext.Post로 직접 게시해 메인 스레드로 복귀한다.</summary>
        private readonly struct MainThreadSwitchAwaitable : INotifyCompletion
        {
            private readonly SteamCloudSaveManager _owner;
            public MainThreadSwitchAwaitable(SteamCloudSaveManager owner) => _owner = owner;
            public MainThreadSwitchAwaitable GetAwaiter() => this;
            public bool IsCompleted => _owner == null || _owner.IsInactive || _owner.IsOnMainThread() || _owner._unitySyncContext == null;

            public void OnCompleted(Action continuation)
            {
                if (continuation == null) return;
                SynchronizationContext ctx = _owner?._unitySyncContext;
                if (_owner == null || _owner.IsInactive || _owner.IsOnMainThread() || ctx == null) { continuation(); return; }
                ctx.Post(static state => ((Action)state)(), continuation);
            }

            public void GetResult() { }
        }
#endif
    }
}
