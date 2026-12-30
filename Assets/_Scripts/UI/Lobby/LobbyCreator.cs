using System;
using Server;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

public class LobbyCreator : MonoBehaviour
{
    [Header("Input Field")]
    [SerializeField] private TMP_InputField _nameInput;
    [SerializeField] private TMP_InputField _passwordInput;

    [Header("Sprites")]
    [SerializeField] private Sprite _publicSprite;
    [SerializeField] private Sprite _privateSprite;

    [Header("Icon")]
    [SerializeField] private Image _icon;

    [Header("Button")]
    [SerializeField] private Button _confirmButton;

    private bool _isCreating;

    private void OnEnable()
    {
        Init();

        _passwordInput.onValueChanged.AddListener(CheckPassword);
        _confirmButton.onClick.AddListener(CreateLobby);
    }

    private void OnDisable()
    {
        _passwordInput.onValueChanged.RemoveListener(CheckPassword);
        _confirmButton.onClick.RemoveListener(CreateLobby);
        _isCreating = false;
    }

    public void Init()
    {
        _nameInput.text = "";
        _passwordInput.text = "";
        _icon.sprite = _publicSprite;
        _isCreating = false;
        if (_confirmButton != null) _confirmButton.interactable = true;
    }

    public void CheckPassword(string value)
    {
        _icon.sprite = string.IsNullOrEmpty(value) ? _publicSprite : _privateSprite;
    }

    /// <summary>Requests room creation with the current form values.</summary>
    public void CreateLobby()
    {
        if (_isCreating) return;

        string roomName = _nameInput != null ? _nameInput.text : string.Empty;
        string roomPassword = _passwordInput != null ? _passwordInput.text : string.Empty;

        RoleSelectionUI.RequestAdmission(() => SendCreateRequest(roomName, roomPassword));
    }

    private async void SendCreateRequest(string roomName, string roomPassword)
    {
        if (_isCreating) return;
        _isCreating = true;

        if (_confirmButton != null) _confirmButton.interactable = false;

        try
        {
            if (ServerManager.Instance == null)
            {
                throw new InvalidOperationException("ServerManager instance is missing.");
            }

            bool started = await ServerManager.Instance.StartHostingAsync(roomName, roomPassword);

            if (!started)
            {
                RoleSelectionUI.CompleteAdmission(false);
                return;
            }

            if (this != null)
            {
                gameObject.SetActive(false);
            }
        }
        catch (Exception exception)
        {
            RoleSelectionUI.CompleteAdmission(false);
            Debug.LogException(exception, this);
        }
        finally
        {
            _isCreating = false;

            if (this != null && _confirmButton != null)
            {
                _confirmButton.interactable = true;
            }
        }
    }
}
