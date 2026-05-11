using UnityEngine;

public class EnergyWispVisual : MonoBehaviour
{
    [Header("Floating")]
    [SerializeField] private float floatAmplitude = 0.08f;
    [SerializeField] private float floatSpeed = 1.5f;

    [Header("Rotation")]
    [SerializeField] private float rotationSpeed = 35f;

    [Header("Pulse")]
    [SerializeField] private float pulseAmount = 0.06f;
    [SerializeField] private float pulseSpeed = 2f;

    private Vector3 startLocalPosition;
    private Vector3 startLocalScale;

    private void Start()
    {
        startLocalPosition = transform.localPosition;
        startLocalScale = transform.localScale;
    }

    private void Update()
    {
        float yOffset = Mathf.Sin(Time.time * floatSpeed) * floatAmplitude;
        transform.localPosition = startLocalPosition + new Vector3(0f, yOffset, 0f);

        transform.Rotate(0f, rotationSpeed * Time.deltaTime, 0f, Space.Self);

        float pulse = 1f + Mathf.Sin(Time.time * pulseSpeed) * pulseAmount;
        transform.localScale = startLocalScale * pulse;
    }
}