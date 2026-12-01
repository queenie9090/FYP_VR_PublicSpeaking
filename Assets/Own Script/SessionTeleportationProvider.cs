using UnityEngine;
using UnityEngine.XR.Interaction.Toolkit;
using UnityEngine.XR.Interaction.Toolkit.Locomotion.Teleportation;

[DefaultExecutionOrder(XRInteractionUpdateOrder.k_LocomotionProviders)]
public class SessionTeleportationProvider : TeleportationProvider
{
    public override bool QueueTeleportRequest(TeleportRequest teleportRequest)
    {
        return isActiveAndEnabled && base.QueueTeleportRequest(teleportRequest);
    }

    protected override void OnDisable()
    {
        validRequest = false;
        currentRequest = default;
        TryEndLocomotion();
        base.OnDisable();
    }
}
