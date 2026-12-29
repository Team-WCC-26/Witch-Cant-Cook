using System;
using Cysharp.Threading.Tasks;
using Server;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class RoomTitleReturn
{
    public static bool IsRunning { get; private set; }

    public static async UniTask RunAsync(bool serverAlreadyRemovedPlayer = false)
    {
        if (IsRunning) return;
        IsRunning = true;
        try
        {
            const string titleScene = "TitleScene";
            if (!Application.CanStreamedLevelBeLoaded(titleScene))
                throw new InvalidOperationException("TitleScene is missing from the build scene list.");

            ServerManager server = ServerManager.Instance;
            if (server != null)
            {
                if (serverAlreadyRemovedPlayer)
                {
                    server.IsEnterRoom = false;
                }
                else if (server.IsConnected && !server.IsHosting)
                {
                    await server.ExitRoomAsync();
                }

                // 호스트/게스트 모두 타이틀 복귀 시 로컬 ServerHost, 전송 계층, Steam 로비를 순서대로 정리한다
                server.StopSessionAndHost();
            }

            StageSelectionSession.Instance.OnRoomLeft();
            await SceneManager.LoadSceneAsync(titleScene);
            if (ObjectPoolManager.Instance != null) ObjectPoolManager.Instance.ReturnRoomObjects();
        }
        finally
        {
            IsRunning = false;
        }
    }
}
