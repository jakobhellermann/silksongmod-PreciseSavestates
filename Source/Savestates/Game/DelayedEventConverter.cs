using System;
using HutongGames.PlayMaker;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PreciseSavestates.Savestates.Game;

// A pending DelayedEvent only fires from its Fsm's delayedEvents, and its FsmEvent isn't serialized, so it is stored by
// event name and remaining time and scheduled again on restore. A fired one is stored as none
public class DelayedEventConverter : JsonConverter {
    // the FSM whose actions are being populated, which owns their delayed events
    internal static Fsm? RestoringFsm;

    public override bool CanConvert(Type objectType) => objectType == typeof(DelayedEvent);

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) {
        var delayed = (DelayedEvent)value!;
        if (delayed.Finished) {
            writer.WriteNull();
            return;
        }

        new JObject {
            ["event"] = delayed.FsmEvent.Name,
            ["target"] = delayed.eventTarget == null ? null : JToken.FromObject(delayed.eventTarget, serializer),
            ["delay"] = delayed.delay,
            ["timer"] = delayed.timer,
        }.WriteTo(writer);
    }

    public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue,
        JsonSerializer serializer) {
        var fsm = RestoringFsm ?? throw new InvalidOperationException("DelayedEvent restored outside of an FSM's actions");
        var token = JToken.ReadFrom(reader);

        if (existingValue is DelayedEvent live) {
            fsm.delayedEvents.Remove(live);
        }

        // savestates from before this converter hold the whole object, without the event's name
        if (token.Type == JTokenType.Null || token.Value<bool?>("eventFired") == true) {
            return null;
        }

        var name = token.Value<string>("event") ?? throw new JsonSerializationException($"DelayedEvent without event: {token}");
        var target = token["target"] is JObject targetToken ? targetToken.ToObject<FsmEventTarget>(serializer) : null;
        var restored = new DelayedEvent(fsm, target, FsmEvent.GetFsmEvent(name), token.Value<float>("delay")) {
            timer = token.Value<float>("timer"),
        };
        fsm.delayedEvents.Add(restored);
        return restored;
    }
}
