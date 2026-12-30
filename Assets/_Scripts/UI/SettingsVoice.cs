using System;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

internal sealed class SettingsVoice : MonoBehaviour
{
    private Transform page;
    private TMP_Text input, output, state, testLabel;
    private Button inputButton, outputButton;
    private RectTransform meter, knob;
    private Image micSwitch;
    private AudioClip clip;
    private string device;
    private float[] samples;
    private bool changing;
    private float startedAt;
    internal bool PageVisible => page.gameObject.activeInHierarchy;

    private void Awake()
    {
        page = transform.Find("Wooden Frame/Volume Page");
        input = page.Find("Choice 0").GetComponent<TMP_Text>();
        output = page.Find("Choice 1").GetComponent<TMP_Text>();
        inputButton = page.Find("Field 0").GetComponent<Button>();
        outputButton = page.Find("Field 1").GetComponent<Button>();
        SettingsMarquee.Bind(inputButton.gameObject, input);
        SettingsMarquee.Bind(outputButton.gameObject, output);
        inputButton.onClick.AddListener(() => Devices(true));
        outputButton.onClick.AddListener(() => Devices(false));
        state = page.Find("Switch State").GetComponent<TMP_Text>();
        knob = (RectTransform)page.Find("Switch Knob");
        var toggle = page.Find("Microphone Switch").GetComponent<Button>();
        micSwitch = (Image)toggle.targetGraphic;
        toggle.onClick.AddListener(GameSettings.TogglePushToTalk);
        testLabel = page.Find("Test Label").GetComponent<TMP_Text>();
        meter = (RectTransform)page.Find("Input Level");
        page.Find("Test Button").GetComponent<Button>().onClick.AddListener(Test);
        StopTest();
    }

    private void Update()
    {
        if (!PageVisible) return;
        var service = VivoxRoomVoice.Connected;
        inputButton.interactable = outputButton.interactable = service != null && !changing && clip == null;
        input.text = service == null ? "시스템 기본값" : service.ActiveInputDevice?.DeviceName ?? "시스템 기본값";
        output.text = service == null ? "연결 후 선택" : service.ActiveOutputDevice?.DeviceName ?? "시스템 기본값";
        bool enabledMic = GameSettings.PushToTalk;
        state.text = enabledMic ? "켜짐" : "꺼짐";
        micSwitch.color = enabledMic ? new Color32(246, 162, 66, 255) : new Color32(67, 43, 38, 255);
        state.color = enabledMic ? new Color32(53, 37, 31, 255) : new Color32(255, 247, 232, 255);
        knob.anchoredPosition = new Vector2(enabledMic ? 955 : 915, knob.anchoredPosition.y);
        state.rectTransform.anchoredPosition = new Vector2(enabledMic ? 914 : 940, state.rectTransform.anchoredPosition.y);
        if (clip == null) return;
        if (!Microphone.IsRecording(device))
        {
            if (Time.unscaledTime - startedAt > 2f)
            {
                StopTest();
                testLabel.text = "입력 장치 확인";
            }
            return;
        }
        int pos = Microphone.GetPosition(device);
        if (pos < 512 && Time.unscaledTime - startedAt < 0.1f) return;
        if (!clip.GetData(samples, (pos + clip.samples - 512) % clip.samples)) return;
        float peak = 0;
        foreach (float sample in samples) peak = Mathf.Max(peak, Mathf.Abs(sample));
        meter.sizeDelta = new Vector2(197 * Mathf.Sqrt(peak), 8);
    }

    private void Devices(bool recording)
    {
        var service = VivoxRoomVoice.Connected;
        if (service == null) return;
        var inputs = service.AvailableInputDevices.OrderByDescending(d => d.DeviceID == "Default System Device").ToArray();
        var outputs = service.AvailableOutputDevices.OrderByDescending(d => d.DeviceID == "Default System Device").ToArray();
        var names = recording ? inputs.Select(d => d.DeviceName) : outputs.Select(d => d.DeviceName);
        GetComponent<SettingsUI>().Choose((recording ? inputButton : outputButton).transform, recording ? input : output, names.ToArray(), async i =>
        {
            if (service != VivoxRoomVoice.Connected) return;
            changing = true;
            try
            {
                if (recording) await service.SetActiveInputDeviceAsync(inputs[i]);
                else await service.SetActiveOutputDeviceAsync(outputs[i]);
                PlayerPrefs.SetString(recording ? "Settings.InputDevice" : "Settings.OutputDevice",
                    recording ? inputs[i].DeviceID : outputs[i].DeviceID);
                PlayerPrefs.Save();
            }
            catch (Exception error) { Debug.LogWarning(error.Message); }
            finally { changing = false; }
        });
    }

    internal static async void RestoreDevices(Unity.Services.Vivox.IVivoxService service)
    {
        try
        {
            string inputId = PlayerPrefs.GetString("Settings.InputDevice");
            string outputId = PlayerPrefs.GetString("Settings.OutputDevice");
            var inputDevice = service.AvailableInputDevices.FirstOrDefault(d => d.DeviceID == inputId);
            var outputDevice = service.AvailableOutputDevices.FirstOrDefault(d => d.DeviceID == outputId);
            if (inputDevice != null) await service.SetActiveInputDeviceAsync(inputDevice);
            if (service == VivoxRoomVoice.Connected && outputDevice != null)
                await service.SetActiveOutputDeviceAsync(outputDevice);
        }
        catch (Exception error) { Debug.LogWarning(error.Message); }
    }

    private void Test()
    {
        if (clip != null) { StopTest(); return; }
        if (changing) return;
        var service = VivoxRoomVoice.Connected;
        device = service?.ActiveInputDevice?.DeviceID == "Default System Device"
            ? null : service?.EffectiveInputDevice?.DeviceName;
        var devices = Microphone.devices;
        if (device != null && !devices.Contains(device))
        {
            var matches = devices.Where(name => device.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 1) device = matches[0];
        }
        if (devices.Length == 0 || (device != null && !devices.Contains(device)) || Microphone.IsRecording(device))
        {
            testLabel.text = "장치 확인";
            return;
        }
        try
        {
            VivoxRoomVoice.Testing = true;
            VivoxRoomVoice.ApplyMicrophone();
            startedAt = Time.unscaledTime;
            Microphone.GetDeviceCaps(device, out int min, out int max);
            int rate = max > 0 ? Mathf.Clamp(AudioSettings.outputSampleRate, min, max) : AudioSettings.outputSampleRate;
            clip = Microphone.Start(device, true, 1, rate);
            if (clip == null) throw new InvalidOperationException("Microphone unavailable");
            samples = new float[512 * clip.channels];
            testLabel.text = "테스트 종료";
        }
        catch (Exception error)
        {
            StopTest();
            testLabel.text = "장치 확인";
            Debug.LogWarning(error.Message);
        }
    }

    private void OnDisable() => StopTest();

    internal void StopTest()
    {
        if (clip != null)
        {
            if (Microphone.IsRecording(device)) Microphone.End(device);
            Destroy(clip);
            clip = null;
        }
        if (VivoxRoomVoice.Testing)
        {
            VivoxRoomVoice.Testing = false;
            VivoxRoomVoice.ApplyMicrophone();
        }
        meter.sizeDelta = new Vector2(0, 8);
        testLabel.text = "테스트 시작";
    }
}
