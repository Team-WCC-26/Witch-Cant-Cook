#if UNITY_EDITOR
using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Wcc.P2P;
using Debug = UnityEngine.Debug;

namespace Wcc.P2P.Editor
{
    /// <summary>
    /// Protocol.csproj / Server.csproj(Release netstandard2.1)를 빌드하고
    /// 산출 DLL 2개만 Assets/Plugins로 동기화하는 에디터 도구.
    /// (Newtonsoft.Json.dll / MemoryPack*.dll은 Unity 패키지와 충돌하므로 절대 복사하지 않는다.)
    /// </summary>
    public static class ServerPluginSyncTool
    {
        private const string SettingsRelativePath = "Assets/Resources/Json/P2PNetworkSettings.json";

        [MenuItem("Tools/WCC/Transport Mode/LocalDevTcp (1PC 로컬 테스트)", priority = 10)]
        public static void SwitchToLocalDevTcp()
        {
            UpdateTransportMode("LocalDevTcp");
        }

        [MenuItem("Tools/WCC/Transport Mode/LocalDevTcp (1PC 로컬 테스트)", true)]
        public static bool ValidateSwitchToLocalDevTcp()
        {
            Menu.SetChecked("Tools/WCC/Transport Mode/LocalDevTcp (1PC 로컬 테스트)", ReadCurrentMode() == "LocalDevTcp");
            return true;
        }

        [MenuItem("Tools/WCC/Transport Mode/SteamP2P (스팀 P2P)", priority = 11)]
        public static void SwitchToSteamP2P()
        {
            UpdateTransportMode("SteamP2P");
        }

        [MenuItem("Tools/WCC/Transport Mode/SteamP2P (스팀 P2P)", true)]
        public static bool ValidateSwitchToSteamP2P()
        {
            Menu.SetChecked("Tools/WCC/Transport Mode/SteamP2P (스팀 P2P)", ReadCurrentMode() == "SteamP2P");
            return true;
        }

        private static string ReadCurrentMode()
        {
            string fullPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", SettingsRelativePath));
            if (!File.Exists(fullPath)) return "SteamP2P";

            string text = File.ReadAllText(fullPath, Encoding.UTF8);
            return text.IndexOf("LocalDevTcp", StringComparison.OrdinalIgnoreCase) >= 0 ? "LocalDevTcp" : "SteamP2P";
        }

        private static void UpdateTransportMode(string mode)
        {
            string fullPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", SettingsRelativePath));
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string content;
            if (File.Exists(fullPath))
            {
                string existing = File.ReadAllText(fullPath, Encoding.UTF8);
                content = System.Text.RegularExpressions.Regex.Replace(
                    existing,
                    "\"transportMode\"\\s*:\\s*\"[^\"]+\"",
                    $"\"transportMode\": \"{mode}\"");
            }
            else
            {
                content = "{\n"
                    + $"  \"transportMode\": \"{mode}\",\n"
                    + "  \"maxPlayers\": 2,\n"
                    + "  \"localTcpHost\": \"127.0.0.1\",\n"
                    + "  \"localTcpPort\": 4040,\n"
                    + "  \"friendsOnlyLobby\": false,\n"
                    + "  \"steamVirtualPort\": 0\n"
                    + "}\n";
            }

            File.WriteAllText(fullPath, content, new UTF8Encoding(false));
            AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
            Debug.Log($"[WCC] 전송 모드를 '{mode}'(으)로 전환했습니다 ({SettingsRelativePath}).");
        }

        [MenuItem("Tools/WCC/Server Data/Fetch & Save ServerData JSON (StreamingAssets)", priority = 20)]
        public static async void FetchAndSaveServerDataJson()
        {
            string outputDir = Path.Combine(Application.streamingAssetsPath, "ServerData");

            try
            {
                EditorUtility.DisplayProgressBar(
                    "WCC Server Data",
                    "Google Sheets에서 서버 전용 데이터 8종을 병렬(Task.WhenAll) 다운로드 및 검증 중...",
                    0.35f);

                await LocalServerHostRegistry.ExportServerDataJsonAsync(outputDir);

                EditorUtility.DisplayProgressBar("WCC Server Data", "AssetDatabase 새로고침 중...", 0.9f);
                AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);

                Debug.Log($"[WCC ServerData] 서버 전용 JSON 8종 저장 완료 -> {outputDir}");
                EditorUtility.DisplayDialog(
                    "WCC Server Data",
                    $"서버 전용 JSON 8종 저장을 완료했습니다.\n경로: Assets/StreamingAssets/ServerData",
                    "확인");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WCC ServerData] JSON 저장 실패: {ex}");
                EditorUtility.DisplayDialog("WCC Server Data 실패", ex.Message, "확인");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        [MenuItem("Tools/WCC/Server Data/Reload ServerData Cache (Init)", priority = 21)]
        public static async void ReloadServerDataCache()
        {
            try
            {
                EditorUtility.DisplayProgressBar(
                    "WCC Server Data",
                    "서버 DataBase 캐시 초기화(로컬 JSON 우선, 없으면 병렬 HTTP) 중...",
                    0.4f);

                await LocalServerHostRegistry.PreloadServerDataAsync(forceReload: true);

                string localDir = Path.Combine(Application.streamingAssetsPath, "ServerData");
                string source = Directory.Exists(localDir) ? "StreamingAssets/ServerData (로컬 JSON)" : "Google Sheets (병렬 HTTP)";
                Debug.Log($"[WCC ServerData] 서버 DataBase 캐시 초기화 완료 (source={source})");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WCC ServerData] 서버 DataBase 초기화 실패: {ex}");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        [MenuItem("Tools/WCC/Server Data/Open ServerData Folder", priority = 22)]
        public static void OpenServerDataFolder()
        {
            string dir = Path.Combine(Application.streamingAssetsPath, "ServerData");
            Directory.CreateDirectory(dir);
            EditorUtility.RevealInFinder(dir);
        }

        [MenuItem("Tools/WCC/Rebuild & Sync Server+Protocol DLLs", priority = 30)]
        public static void RebuildAndSync()
        {
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string protocolCsproj = Path.Combine(projectRoot, "Protocol", "Protocol.csproj");
            string serverCsproj = Path.Combine(projectRoot, "Server", "Server.csproj");

            if (!File.Exists(protocolCsproj) || !File.Exists(serverCsproj))
            {
                Debug.LogError($"[ServerPluginSync] csproj를 찾을 수 없습니다: {protocolCsproj} / {serverCsproj}");
                return;
            }

            try
            {
                EditorUtility.DisplayProgressBar("WCC Plugin Sync", "Protocol.csproj 빌드 중...", 0.2f);
                if (!RunDotnetBuild(projectRoot, protocolCsproj)) return;

                EditorUtility.DisplayProgressBar("WCC Plugin Sync", "Server.csproj 빌드 중...", 0.55f);
                if (!RunDotnetBuild(projectRoot, serverCsproj)) return;

                EditorUtility.DisplayProgressBar("WCC Plugin Sync", "DLL 복사 중...", 0.85f);

                string protocolSrc = Path.Combine(projectRoot, "Protocol", "bin", "Release", "netstandard2.1", "Protocol.dll");
                string serverSrc = Path.Combine(projectRoot, "Server", "bin", "Release", "netstandard2.1", "Server.dll");

                string protocolDst = Path.Combine(Application.dataPath, "Plugins", "Protocol.dll");
                string serverDir = Path.Combine(Application.dataPath, "Plugins", "Server");
                string serverDst = Path.Combine(serverDir, "Server.dll");

                Directory.CreateDirectory(serverDir);
                File.Copy(protocolSrc, protocolDst, overwrite: true);
                File.Copy(serverSrc, serverDst, overwrite: true);

                AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
                Debug.Log("[ServerPluginSync] Protocol.dll 및 Server.dll 동기화 완료.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[ServerPluginSync] 동기화 실패: {ex}");
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }
        }

        private static bool RunDotnetBuild(string workingDir, string csprojPath)
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = "dotnet",
                Arguments = $"build \"{csprojPath}\" -c Release -f netstandard2.1",
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            using Process process = Process.Start(startInfo);
            if (process == null)
            {
                Debug.LogError("[ServerPluginSync] dotnet 프로세스를 시작할 수 없습니다.");
                return false;
            }

            // stdout/stderr 파이프 버퍼 데드락 방지를 위해 stderr를 비동기로 병렬 드레인한다
            Task<string> stderrTask = Task.Run(() => process.StandardError.ReadToEnd());
            string stdout = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            string stderr = stderrTask.GetAwaiter().GetResult();

            if (process.ExitCode != 0)
            {
                Debug.LogError($"[ServerPluginSync] 빌드 실패 ({Path.GetFileName(csprojPath)}, exit={process.ExitCode}):\n{stdout}\n{stderr}");
                return false;
            }

            Debug.Log($"[ServerPluginSync] 빌드 성공: {Path.GetFileName(csprojPath)}");
            return true;
        }
    }
}
#endif
