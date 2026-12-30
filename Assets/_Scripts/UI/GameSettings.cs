using UnityEngine;

internal static class GameSettings
{
    internal enum Option { Master, Music, Effects, Voice, Sensitivity }
    private static readonly int[] values = new int[5];
    internal static float Sensitivity => values[(int)Option.Sensitivity] * 0.05f;
    internal static bool PushToTalk { get; private set; }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void Load()
    {
        foreach (Option option in System.Enum.GetValues(typeof(Option)))
        {
            bool look = option == Option.Sensitivity;
            int fallback = look ? 20 : 100;
            values[(int)option] = Mathf.Clamp(PlayerPrefs.GetInt("Settings." + option, fallback),
                look ? 5 : 0, look ? 80 : 100);
        }
        PushToTalk = PlayerPrefs.GetInt("Settings.PushToTalk", 0) == 1;
    }

    internal static int Get(Option option) => values[(int)option];

    internal static float Gain(bool music) =>
        Get(Option.Master) * Get(music ? Option.Music : Option.Effects) * 0.0001f;

    internal static void Set(Option option, int value)
    {
        if (Get(option) == value) return;
        values[(int)option] = value;
        PlayerPrefs.SetInt("Settings." + option, value);
        if (option == Option.Sensitivity) return;
        if (option != Option.Voice) SoundManager.GetOrCreate().RefreshVolumes();
        if (option == Option.Master || option == Option.Voice) VivoxRoomVoice.ApplyVolume();
    }

    internal static void TogglePushToTalk()
    {
        PushToTalk = !PushToTalk;
        PlayerPrefs.SetInt("Settings.PushToTalk", PushToTalk ? 1 : 0);
        PlayerPrefs.Save();
        VivoxRoomVoice.ApplyMicrophone();
    }
}
