using System;
using System.Text;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Vivox;
using UnityEngine;

internal sealed class VivoxRoomVoice
{
    #region State

    private const float RetryDelay = 5f;

    private readonly Func<string> getRoomCode;
    private IVivoxService service;
    internal static IVivoxService Connected { get; private set; }
    internal static bool Testing { get; set; }

    private static bool? inputMuted;

    internal static void ApplyMicrophone()
    {
        if (Connected == null || !Connected.IsLoggedIn) return;
        bool muted = Testing || GameSettings.PushToTalk &&
            (!Application.isFocused || UnityEngine.InputSystem.Keyboard.current?.mKey.isPressed != true);
        if (inputMuted == muted) return;
        if (muted) Connected.MuteInputDevice();
        else Connected.UnmuteInputDevice();
        inputMuted = muted;
    }

    internal static void ApplyVolume()
    {
        if (Connected == null || !Connected.IsLoggedIn) return;
        float gain = GameSettings.Get(GameSettings.Option.Master) * GameSettings.Get(GameSettings.Option.Voice) / 10000f;
        if (gain == 0) Connected.MuteOutputDevice();
        else
        {
            Connected.SetOutputDeviceVolume(Mathf.RoundToInt(50 * (gain - 1)));
            Connected.UnmuteOutputDevice();
        }
    }
    private string joinedRoom = "";
    private string appliedRoom = "";
    private string requestedRoom = "";
    private float retryAt;
    private bool reconciling;
    private bool stopped;

    internal VivoxRoomVoice(Func<string> getRoomCode) => this.getRoomCode = getRoomCode;

    #endregion

    #region Room Lifecycle

    internal void Tick()
    {
        if (stopped) return;
        ApplyMicrophone();

        string room = getRoomCode();
        if (requestedRoom != room)
        {
            requestedRoom = room;
            retryAt = 0;
        }

        if (reconciling || Time.unscaledTime < retryAt) return;
        if (appliedRoom == room && joinedRoom == room) return;
        Reconcile(room);
    }

    internal void Stop()
    {
        Connected = null;
        stopped = true;
        if (!reconciling) Reconcile("");
    }

    private async void Reconcile(string room)
    {
        reconciling = true;
        try
        {
            if (!string.IsNullOrEmpty(joinedRoom))
            {
                Connected = null;
                service.MuteInputDevice();
                string oldChannel = GetChannelName(joinedRoom);
                if (service.IsLoggedIn && service.ActiveChannels.ContainsKey(oldChannel))
                    await service.LeaveChannelAsync(oldChannel);
                joinedRoom = "";
            }

            appliedRoom = "";
            if (string.IsNullOrEmpty(room) || !IsCurrentRoom(room)) return;

            if (service == null)
            {
                await UnityServices.InitializeAsync();
                if (!IsCurrentRoom(room)) return;
                if (!AuthenticationService.Instance.IsSignedIn)
                    await AuthenticationService.Instance.SignInAnonymouslyAsync();
                if (!IsCurrentRoom(room)) return;

                var vivox = VivoxService.Instance;
                await vivox.InitializeAsync();
                service = vivox;
                service.ConnectionFailedToRecover += OnConnectionLost;
                service.ChannelLeft += OnChannelLeft;
            }

            if (!IsCurrentRoom(room)) return;
            if (!service.IsLoggedIn) await service.LoginAsync();
            if (!IsCurrentRoom(room)) return;

            service.MuteInputDevice();
            string channel = GetChannelName(room);
            joinedRoom = room;
            await service.JoinGroupChannelAsync(channel, ChatCapability.AudioOnly);
            if (!IsCurrentRoom(room)) return;

            inputMuted = null;
            Connected = service;
            SettingsVoice.RestoreDevices(service);
            ApplyVolume();
            ApplyMicrophone();
            appliedRoom = room;
        }
        catch (Exception exception)
        {
            retryAt = Time.unscaledTime + RetryDelay;
            Debug.LogWarning($"Room voice connection failed: {exception.GetType().Name}");
        }
        finally
        {
            reconciling = false;
            if (stopped && service != null)
            {
                service.ConnectionFailedToRecover -= OnConnectionLost;
                service.ChannelLeft -= OnChannelLeft;
                try
                {
                    service.MuteInputDevice();
                    if (service.IsLoggedIn) await service.LogoutAsync();
                }
                catch (Exception exception)
                {
                    Debug.LogWarning($"Room voice cleanup failed: {exception.GetType().Name}");
                }
            }
        }
    }

    private bool IsCurrentRoom(string room) => !stopped && getRoomCode() == room;

    private void OnConnectionLost()
    {
        Connected = null;
        appliedRoom = "";
    }

    private void OnChannelLeft(string channel)
    {
        if (!string.IsNullOrEmpty(joinedRoom) && channel == GetChannelName(joinedRoom))
            OnConnectionLost();
    }

    private static string GetChannelName(string room)
    {
        string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(room))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"witch-room-{encoded}";
    }

    #endregion
}
