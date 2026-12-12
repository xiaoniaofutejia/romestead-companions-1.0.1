using CandideCreator.Shared.Serialization;
using CandideServer.Entities;
using CandideServer.MessageModels.PlayerCharacters.ComplexActions;
using Microsoft.Xna.Framework;
using Shared.Combat;

namespace RomesteadBot;

sealed class EntityCarrying(BotClient client, CandideReflection reflection, Navigator navigator,
    CharacterController character, Guid playerEntity)
{
    public bool Owns(ServerEntityModel? entity, Guid item, Guid world) => entity?.Id == item
        && entity.WorldId == world && entity.CarrierEntityId == playerEntity && !entity.IsThrown;

    public bool CarryTo(Vector2 target, CancellationToken cancellation)
    {
        float speed = character.MaxSpeed;
        character.MaxSpeed = Math.Min(speed, 72f);
        try { return navigator.MoveTo(target.X, target.Y, maxIterations: 1, cancellation: cancellation); }
        finally { character.MaxSpeed = speed; }
    }

    public GetPlayerAttachResponse? Lift(Guid target, CancellationToken cancellation)
    {
        GetPlayerAttachResponse? response = null;
        ushort id = client.ReserveRequestId();
        void OnResponse(ushort request, byte[] payload, bool compressed)
        {
            if (request == id) response = MessageCodec.DecodeDynamic(reflection, payload, compressed) as GetPlayerAttachResponse;
        }
        client.OnResponse += OnResponse;
        try
        {
            cancellation.ThrowIfCancellationRequested();
            var request = new GetPlayerAttachRequest { TargetEntityId = target, AttachPriority = EntityAttachPriority.PlayerOrNpc, ActionId = 10 };
            client.Send(MessageCodec.BuildGetRequest(reflection, id, "player-get-player-attach-request", request));
            client.PumpUntil(() => response != null, 1800, cancellation);
            return response;
        }
        finally
        {
            client.OnResponse -= OnResponse;
        }
    }

    public void Release(Vector3? drop = null)
    {
        if (client.Connected)
            client.Send(MessageCodec.BuildEvent(reflection, "player-player-detach", new PlayerDetachActionMessage
                { ActionId = drop.HasValue ? 18 : 11, DetachPosition = drop }));
    }
}
