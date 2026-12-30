using System;
using System.IO;
using UnityEngine;
using Wcc.P2P;

/// <summary>
/// Steam Cloud 단일 세이브 파일 동기화 임시 테스트 스크립트 (테스트 완료 후 삭제 가능).
/// 빈 GameObject에 붙인 뒤 플레이 모드에서 Inspector 컴포넌트 우클릭(⋮) 컨텍스트 메뉴로 실행한다.
/// </summary>
public sealed class SteamCloudSaveTest : MonoBehaviour
{
    [Tooltip("선택사항: SteamCloudSaveSample.json을 연결하면 해당 내용을 로컬 세이브로 복사합니다. 비워두면 기본 샘플 JSON을 생성합니다.")]
    [SerializeField] private TextAsset _sampleSaveJson = null;

    [Tooltip("내용 변경 테스트용 메모 (값을 바꾸고 1번을 다시 누르면 파일 내용이 달라져 업로드/충돌 테스트 가능)")]
    [SerializeField] private string _testNote = "initial";

    [ContextMenu("1. 샘플 로컬 세이브 파일 생성")]
    private void CreateLocalSampleFile()
    {
        string saveDir = Path.Combine(Application.persistentDataPath, "Saves");
        string savePath = Path.Combine(saveDir, SteamCloudSaveManager.DefaultSaveFileName);

        if (Application.isPlaying)
        {
            SteamCloudSaveManager cloud = SteamCloudSaveManager.EnsureCreated();
            saveDir = cloud.LocalSaveDirectory;
            savePath = cloud.LocalSaveFilePath;
        }

        Directory.CreateDirectory(saveDir);

        string json = _sampleSaveJson != null
            ? _sampleSaveJson.text
            : BuildFallbackSampleJson(_testNote);

        File.WriteAllText(savePath, json);
        Debug.Log($"[SteamCloudSaveTest] 로컬 샘플 세이브 생성 완료: {savePath}\n{json}");
    }

    [ContextMenu("2. Steam Cloud 업로드 (동기)")]
    private void UploadSync()
    {
        if (!RequirePlayMode()) return;

        SteamCloudSaveManager cloud = SteamCloudSaveManager.EnsureCreated();
        SteamCloudSyncResult result = cloud.Upload();
        LogResult("Upload", cloud, result);
    }

    [ContextMenu("3. Steam Cloud 업로드 (비동기)")]
    private async void UploadAsync()
    {
        if (!RequirePlayMode()) return;

        SteamCloudSaveManager cloud = SteamCloudSaveManager.EnsureCreated();
        SteamCloudSyncResult result = await cloud.UploadAsync();
        LogResult("UploadAsync", cloud, result);
    }

    [ContextMenu("4. Steam Cloud 양방향 동기화 (Sync)")]
    private async void SyncAsync()
    {
        if (!RequirePlayMode()) return;

        SteamCloudSaveManager cloud = SteamCloudSaveManager.EnsureCreated();
        SteamCloudSyncResult result = await cloud.SyncAsync();
        LogResult("SyncAsync", cloud, result);
    }

    [ContextMenu("5. Steam Cloud 다운로드 (Download)")]
    private async void DownloadAsync()
    {
        if (!RequirePlayMode()) return;

        SteamCloudSaveManager cloud = SteamCloudSaveManager.EnsureCreated();
        SteamCloudSyncResult result = await cloud.DownloadAsync();
        LogResult("DownloadAsync", cloud, result);

        if (result.IsSuccess && File.Exists(cloud.LocalSaveFilePath))
        {
            Debug.Log($"[SteamCloudSaveTest] 다운로드된 내용:\n{File.ReadAllText(cloud.LocalSaveFilePath)}");
        }
    }

    [ContextMenu("6. 현재 로컬-클라우드 상태 확인 (Inspect)")]
    private void InspectState()
    {
        if (!RequirePlayMode()) return;

        SteamCloudSaveManager cloud = SteamCloudSaveManager.EnsureCreated();
        bool available = cloud.IsCloudAvailable();
        SteamCloudFileSnapshot snap = cloud.Inspect(compareContent: true);

        Debug.Log(
            $"[SteamCloudSaveTest] Available={available}\n" +
            $"LocalPath={cloud.LocalSaveFilePath}\n" +
            $"CloudKey={cloud.CloudFileName}\n" +
            $"Local(Exists={snap.LocalExists}, Size={snap.LocalSizeBytes}, Utc={snap.LocalTimestampUtc})\n" +
            $"Cloud(Exists={snap.CloudExists}, Size={snap.CloudSizeBytes}, Utc={snap.CloudTimestampUtc})\n" +
            $"IsContentIdentical={snap.IsContentIdentical}");
    }

    [ContextMenu("7. 로컬 파일만 삭제 (클라우드 복구 테스트용)")]
    private void DeleteLocalOnly()
    {
        if (!RequirePlayMode()) return;

        SteamCloudSaveManager cloud = SteamCloudSaveManager.EnsureCreated();
        SteamCloudSyncResult result = cloud.Delete(deleteLocal: true, deleteCloud: false);
        LogResult("DeleteLocalOnly", cloud, result);
    }

    [ContextMenu("8. 로컬 + 클라우드 모두 삭제 (테스트 정리)")]
    private void DeleteBoth()
    {
        if (!RequirePlayMode()) return;

        SteamCloudSaveManager cloud = SteamCloudSaveManager.EnsureCreated();
        SteamCloudSyncResult result = cloud.Delete(deleteLocal: true, deleteCloud: true);
        LogResult("DeleteBoth", cloud, result);
    }

    private static bool RequirePlayMode()
    {
        if (Application.isPlaying) return true;
        Debug.LogWarning("[SteamCloudSaveTest] Steam API 테스트는 Unity 플레이 모드에서 실행해주세요.");
        return false;
    }

    private static void LogResult(string label, SteamCloudSaveManager cloud, SteamCloudSyncResult result)
    {
        Debug.Log(
            $"[SteamCloudSaveTest] {label} -> Status={result.Status}, Action={result.Action}, " +
            $"CloudKey={cloud.CloudFileName}, Msg={result.Message}");
    }

    private static string BuildFallbackSampleJson(string note)
    {
        string safeNote = (note ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");
        string utcNow = DateTime.UtcNow.ToString("O");

        return "{\n" +
               "  \"version\": 1,\n" +
               $"  \"savedAtUtc\": \"{utcNow}\",\n" +
               $"  \"note\": \"{safeNote}\",\n" +
               "  \"slots\": [\n" +
               "    { \"slotIndex\": 0, \"isEmpty\": false, \"stageId\": 3, \"gold\": 1250 },\n" +
               "    { \"slotIndex\": 1, \"isEmpty\": false, \"stageId\": 1, \"gold\": 300 },\n" +
               "    { \"slotIndex\": 2, \"isEmpty\": true, \"stageId\": 0, \"gold\": 0 }\n" +
               "  ]\n" +
               "}\n";
    }
}
