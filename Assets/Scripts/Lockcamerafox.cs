using UnityEngine;

/// <summary>
/// Not needed — FOV is controlled by XR subsystem on headset,
/// and by camera component directly in desktop (non-XR) mode.
/// Script is disabled.
/// </summary>
public class LockCameraFOV : MonoBehaviour
{
    [Range(60f, 120f)]
    public float targetFOV = 85f;
    public bool continuousUpdate = true;

    void Start()
    {
        enabled = false;
    }
}
