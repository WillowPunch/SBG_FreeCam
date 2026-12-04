using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using System;
using System.Reflection;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.Rendering;

namespace SBG_FreeCam;

// Here are some basic resources on code style and naming conventions to help
// you in your first CSharp plugin!
// https://learn.microsoft.com/en-us/dotnet/csharp/fundamentals/coding-style/coding-conventions
// https://learn.microsoft.com/en-us/dotnet/csharp/fundamentals/coding-style/identifier-names
// https://learn.microsoft.com/en-us/dotnet/standard/design-guidelines/names-of-namespaces

// This BepInAutoPlugin attribute comes from the Hamunii.BepInEx.AutoPlugin
// NuGet package, and it will generate the BepInPlugin attribute for you!
// For more info, see https://github.com/Hamunii/BepInEx.AutoPlugin
[BepInAutoPlugin]
public partial class Plugin : BaseUnityPlugin
{

    internal static ManualLogSource Log { get; private set; } = null!;

    private const int FreeCameraInputMode = 4096;

    private ConfigEntry<KeyCode> toggleKey = null!;

    private ConfigEntry<float> speed = null!;

    private ConfigEntry<float> lookSpeed = null!;

    private ConfigEntry<KeyCode> rollLeft = null!;

    private ConfigEntry<KeyCode> rollRight = null!;

    private ConfigEntry<bool> invertX = null!;

    private ConfigEntry<bool> invertY = null!;

    private ConfigEntry<KeyCode> cinematicToggleKey = null!;

    private ConfigEntry<KeyCode> resetRollToggleKey = null!;

    private ConfigEntry<float> cinematicSmoothnessAmount = null!;

    private ConfigEntry<bool> hideHud = null!;

    private bool active;

    private bool inputApiWarningLogged;

    private Type? inputManagerType;

    private Type? inputModeType;

    private CursorLockMode previousCursorLockState;

    private bool previousCursorVisible;

    private Vector3 pos;

    private float yaw;

    private float pitch;

    private float targetYaw;

    private float targetPitch;

    private float yawVelocity;

    private float pitchVelocity;

    private float roll;

    private bool cinematicCameraActive;

    private float speedMul = 1f;

    private void Awake()
    {
        Log = Logger;
        inputManagerType = FindGameType("InputManager");
        inputModeType = FindGameType("InputMode");
        toggleKey = Config.Bind("Controls", "ToggleKey", KeyCode.Keypad0, "Key that switches free camera on and off.");
        speed = Config.Bind("Controls", "Speed", 15f, new ConfigDescription("Flying speed in metres per second (Shift = 4x, Alt = 0.25x).", new AcceptableValueRange<float>(1f, 1000f)));
        lookSpeed = Config.Bind("Controls", "MouseSensitivity", 0.12f, new ConfigDescription("Degrees turned per pixel of mouse movement.", new AcceptableValueRange<float>(0.01f, 1f)));
        invertX = Config.Bind("Controls", "Invert X-axis", false, "Should the input of X-axis be inverted.");
        invertY = Config.Bind("Controls", "Invert Y-axis", false, "Should the input of Y-axis be inverted.");
        rollLeft = Config.Bind("Controls", "RollCounterclockwise", KeyCode.Keypad4, "Key that tilts camera on the Z-axis counterclockwise.");
        rollRight = Config.Bind("Controls", "RollClockwise", KeyCode.Keypad6, "Key that tilts camera on the Z-axis clockwise.");
        cinematicToggleKey = Config.Bind("Controls", "CinematicToggle", KeyCode.Keypad5, "Toggle for smooth camera panning (Minecraft-style).");
        resetRollToggleKey = Config.Bind("Controls", "ResetRollToggle", KeyCode.Keypad9, "Press to immediately snap roll to 0.");
        cinematicSmoothnessAmount = Config.Bind("Controls", "CinematicSmoothness", 0.5f, new ConfigDescription("Camera rotation smoothing time in seconds; higher values produce slower, smoother movement.", new AcceptableValueRange<float>(0.01f, 4f)));
        hideHud = Config.Bind("HUD", "HideHUDInFreeCam", true, "Hides HUD as you enter Free Camera mode. Right now, without it, all map markers freeze in place when you move the cam.");
        RenderPipelineManager.beginCameraRendering += OnBeginCamera;
        Log.LogInfo($"FreeCam ready: press {toggleKey.Value}.");
    }

    private void OnDestroy()
    {
        RenderPipelineManager.beginCameraRendering -= OnBeginCamera;
        Stop();
    }

    private void Update()
    {
        Keyboard current = Keyboard.current;
        if (current == null)
        {
            if (active)
            {
                Stop();
            }

            return;
        }

        if (ToggleKeyPressed(current, toggleKey) && !IsTyping())
        {
            if (active)
            {
                Stop();
            }
            else
            {
                Start_();
            }
        }

        if (ToggleKeyPressed(current, cinematicToggleKey) && !IsTyping())
        {
            cinematicCameraActive = !cinematicCameraActive;
            targetYaw = yaw;
            targetPitch = pitch;
            yawVelocity = 0f;
            pitchVelocity = 0f;
        }


        if (!active)
        {
            return;
        }

        if (Camera.main == null)
        {
            Stop();
            return;
        }

        Mouse currentMouse = Mouse.current;
        if (currentMouse != null)
        {
            Vector2 mouseDelta = currentMouse.delta.ReadValue();
            targetYaw += mouseDelta.x * lookSpeed.Value * (invertX.Value ? -1 : 1);
            targetPitch = Mathf.Clamp(targetPitch - mouseDelta.y * lookSpeed.Value * (invertY.Value ? -1 : 1), -89f, 89f);

            float scroll = currentMouse.scroll.ReadValue().y;
            if (scroll != 0f)
            {
                speedMul = Mathf.Clamp(speedMul * (scroll > 0f ? 1.2f : 5f / 6f), 0.05f, 20f);
            }
        }

        if (cinematicCameraActive)
        {
            float smoothTime = cinematicSmoothnessAmount.Value;
            float deltaTime = Time.unscaledDeltaTime;
            yaw = Mathf.SmoothDampAngle(yaw, targetYaw, ref yawVelocity, smoothTime, Mathf.Infinity, deltaTime);
            pitch = Mathf.SmoothDamp(pitch, targetPitch, ref pitchVelocity, smoothTime, Mathf.Infinity, deltaTime);
        }
        else
        {
            yaw = targetYaw;
            pitch = targetPitch;
        }

        Quaternion rotation = Quaternion.Euler(pitch, yaw, 0f);
        Vector3 movement = Vector3.zero;
        if (current.wKey.isPressed)
        {
            movement += rotation * Vector3.forward;
        }
        if (current.sKey.isPressed)
        {
            movement -= rotation * Vector3.forward;
        }
        if (current.dKey.isPressed)
        {
            movement += rotation * Vector3.right;
        }
        if (current.aKey.isPressed)
        {
            movement -= rotation * Vector3.right;
        }
        if (current.spaceKey.isPressed || current.eKey.isPressed)
        {
            movement += Vector3.up;
        }
        if (current.leftCtrlKey.isPressed || current.qKey.isPressed)
        {
            movement -= Vector3.up;
        }

        float movementSpeed = speed.Value * speedMul * (current.leftShiftKey.isPressed ? 4f : 1f) * (current.leftAltKey.isPressed ? 0.25f : 1f);
        pos += movement.normalized * movementSpeed * Time.unscaledDeltaTime;
        Cursor.lockState = CursorLockMode.Locked;
        Cursor.visible = false;
    }

    private bool ToggleKeyPressed(Keyboard keyboard, ConfigEntry<KeyCode> toggleOrCinematicToggleKey)
    {
        string keyName = toggleOrCinematicToggleKey.Value.ToString();
        if (keyName.StartsWith("Alpha", StringComparison.Ordinal))
        {
            keyName = "Digit" + keyName.Substring(5);
        }
        else if (keyName.StartsWith("Keypad", StringComparison.Ordinal))
        {
            keyName = "Numpad" + keyName.Substring(6);
        }

        if (!Enum.TryParse(keyName, ignoreCase: true, out Key key) || key == Key.None)
        {
            return false;
        }

        KeyControl keyControl = keyboard[key];
        return keyControl != null && keyControl.wasPressedThisFrame;
    }

    private void OnBeginCamera(ScriptableRenderContext context, Camera camera)
    {
        if (active && camera == Camera.main)
        {
            camera.transform.SetPositionAndRotation(pos, Quaternion.Euler(pitch, yaw, 0f));
        }
    }

    private void Start_()
    {
        Camera mainCamera = Camera.main;
        if (mainCamera == null)
        {
            return;
        }

        Transform cameraTransform = mainCamera.transform;
        pos = cameraTransform.position;
        Vector3 eulerAngles = cameraTransform.eulerAngles;
        yaw = eulerAngles.y;
        pitch = eulerAngles.x > 180f ? eulerAngles.x - 360f : eulerAngles.x;
        targetYaw = yaw;
        targetPitch = pitch;
        yawVelocity = 0f;
        pitchVelocity = 0f;
        previousCursorLockState = Cursor.lockState;
        previousCursorVisible = Cursor.visible;
        active = true;
        cinematicCameraActive = false;
        SetGameInput(on: false);
        Log.LogInfo("Free camera on.");
    }

    private void Stop()
    {
        if (!active)
        {
            return;
        }

        active = false;
        SetGameInput(on: true);
        Cursor.lockState = previousCursorLockState;
        Cursor.visible = previousCursorVisible;
        Log.LogInfo("Free camera off.");
    }

    private void SetGameInput(bool on)
    {
        if (!TryGetInputTypes(out Type? managerType, out Type? inputModeType))
        {
            return;
        }

        string methodName = on ? "DisableMode" : "EnableMode";
        MethodInfo? method = managerType.GetMethod(
            methodName,
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            binder: null,
            types: new[] { inputModeType },
            modifiers: null);
        if (method == null)
        {
            WarnInputApi($"Game input API method '{methodName}' was not found.");
            return;
        }

        try
        {
            method.Invoke(null, new[] { Enum.ToObject(inputModeType, FreeCameraInputMode) });
        }
        catch (Exception exception)
        {
            Log.LogWarning($"Couldn't switch game input: {exception.GetBaseException().Message}");
        }
    }

    private bool IsTyping()
    {
        if (!TryGetInputTypes(out Type? managerType, out _))
        {
            return false;
        }

        PropertyInfo? currentModeProperty = managerType.GetProperty(
            "CurrentMode",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
        if (currentModeProperty == null)
        {
            WarnInputApi("Game input API property 'CurrentMode' was not found.");
            return false;
        }

        try
        {
            object? currentMode = currentModeProperty.GetValue(null);
            return currentMode != null && (Convert.ToInt32(currentMode) & 0x3E0) != 0;
        }
        catch (Exception exception)
        {
            WarnInputApi($"Couldn't read the game input mode: {exception.GetBaseException().Message}");
            return false;
        }
    }

    private bool TryGetInputTypes(out Type managerType, out Type inputModeType)
    {
        if (this.inputManagerType != null && this.inputModeType != null)
        {
            managerType = this.inputManagerType;
            inputModeType = this.inputModeType;
            return true;
        }

        managerType = null!;
        inputModeType = null!;
        WarnInputApi("Game input types 'InputManager' or 'InputMode' were not found; game input integration is unavailable.");
        return false;
    }

    private static Type? FindGameType(string typeName)
    {
        foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type? type = assembly.GetType(typeName, throwOnError: false);
            if (type != null)
            {
                return type;
            }
        }

        return null;
    }

    private void WarnInputApi(string message)
    {
        if (inputApiWarningLogged)
        {
            return;
        }

        inputApiWarningLogged = true;
        Log.LogWarning(message);
    }

}
