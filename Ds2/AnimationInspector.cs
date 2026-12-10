using OdradekSharp.Rtti;

namespace OdradekSharp.Ds2;

/// <summary>
/// Inspects <c>SkeletonAnimationResource</c> and <c>DSSimpleAnimationComponentResource</c> objects,
/// resolving duration, frame count, skeleton reference, and animation events (Text / Sound / Tag).
/// </summary>
public static class AnimationInspector
{
    public sealed record AnimEventInfo(
        float StartTime,
        float Duration,
        ObjectId PayloadId,
        string PayloadType,
        string? Text,
        int? EventId,
        string? SoundName);

    public sealed record AnimationInfo(
        int? Index,
        ObjectId Id,
        ObjectId? SkeletonId,
        string LoopMode,
        float ComputedDuration,
        float SampleRate,
        int ApproxFrames,
        ObjectId? EventsId,
        List<AnimEventInfo> Events)
    {
        public string SummaryLabel
        {
            get
            {
                var parts = new List<string>();
                foreach (var ev in Events)
                {
                    if (!string.IsNullOrEmpty(ev.SoundName) && !parts.Contains(ev.SoundName))
                        parts.Add(ev.SoundName);
                    else if (!string.IsNullOrEmpty(ev.Text) && !parts.Contains(ev.Text))
                        parts.Add(ev.Text);
                }
                return parts.Count > 0 ? string.Join(", ", parts) : "";
            }
        }
    }

    public sealed record SimpleAnimComponentInfo(
        ObjectId ComponentId,
        ObjectId? EventMappingsId,
        List<AnimationInfo> Animations);

    /// <summary>Reads a single <c>SkeletonAnimationResource</c> and resolves its events and sound names.</summary>
    public static AnimationInfo InspectAnimation(
        DecimaGame game,
        ObjectId animId,
        int? index = null,
        IReadOnlyDictionary<int, string>? soundEventMap = null)
    {
        var obj = game.ReadObject(animId, readSubgroups: false);
        var skelId = obj["Skeleton"] is ObjectRef sr ? sr.Id : (ObjectId?)null;
        var eventsId = obj["Events"] is ObjectRef er ? er.Id : (ObjectId?)null;
        var loopMode = obj["LoopMode"]?.ToString() ?? "";
        var duration = ToFloat(obj["ComputedDuration"]);
        var sampleRate = ToFloat(obj["SampleRate"]);
        var approxFrames = sampleRate > 0 ? (int)MathF.Round(duration * sampleRate) + 1 : 0;

        var events = new List<AnimEventInfo>();
        if (eventsId.HasValue)
        {
            var evRes = game.ReadObject(eventsId.Value, readSubgroups: false);
            foreach (var item in evRes.GetList("Events"))
            {
                if (item is not TypedObject evObj) continue;
                var startTime = ToFloat(evObj["StartTime"]);
                var evDur = ToFloat(evObj["Duration"]);
                if (evObj["Payload"] is not ObjectRef pr) continue;

                var payload = game.ReadObject(pr.Id, readSubgroups: false);
                var pType = payload.Type.Name;
                string? text = payload.Get<string>("Text")
                    ?? payload.Get<string>("Tag")
                    ?? payload.Get<string>("Name");
                int? eventId = payload["EventID"] is int eid ? eid : null;
                string? soundName = null;

                if (payload["Sound"] is ObjectRef soundRef)
                    soundName = TryReadSoundName(game, soundRef.Id);
                if (string.IsNullOrEmpty(soundName) && eventId.HasValue && soundEventMap is not null)
                    soundEventMap.TryGetValue(eventId.Value, out soundName);

                events.Add(new AnimEventInfo(startTime, evDur, pr.Id, pType, text, eventId, soundName));
            }
        }

        return new AnimationInfo(index, animId, skelId, loopMode, duration, sampleRate, approxFrames, eventsId, events);
    }

    /// <summary>
    /// Reads a <c>DSSimpleAnimationComponentResource</c> and inspects every entry in
    /// <c>AnimationResources[0..N-1]</c>.
    /// </summary>
    public static SimpleAnimComponentInfo InspectSimpleAnimationComponent(DecimaGame game, ObjectId compId)
    {
        var comp = game.ReadObject(compId, readSubgroups: false);
        var mappingsId = comp["EventMappings"] is ObjectRef mr ? mr.Id : (ObjectId?)null;
        var soundMap = mappingsId.HasValue ? ReadSoundEventMappings(game, mappingsId.Value) : null;

        var anims = new List<AnimationInfo>();
        var list = comp.GetList("AnimationResources");
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is ObjectRef ar)
                anims.Add(InspectAnimation(game, ar.Id, i, soundMap));
        }

        return new SimpleAnimComponentInfo(compId, mappingsId, anims);
    }

    private static Dictionary<int, string> ReadSoundEventMappings(DecimaGame game, ObjectId mappingsId)
    {
        var map = new Dictionary<int, string>();
        var obj = game.ReadObject(mappingsId, readSubgroups: false);
        foreach (var item in obj.GetList("SoundEventMappings"))
        {
            if (item is not TypedObject m) continue;
            if (m["ID"] is not int id) continue;
            if (m["Sound"] is ObjectRef sr)
            {
                var name = TryReadSoundName(game, sr.Id);
                if (!string.IsNullOrEmpty(name))
                    map[id] = name;
            }
        }
        return map;
    }

    private static string? TryReadSoundName(DecimaGame game, ObjectId soundId)
    {
        try
        {
            var sObj = game.ReadObject(soundId, readSubgroups: false);
            return sObj.Get<string>("ResourceName") ?? sObj.Get<string>("Name");
        }
        catch
        {
            return null;
        }
    }

    private static float ToFloat(object? v) => v switch
    {
        float f => f,
        double d => (float)d,
        int i => i,
        _ => 0f,
    };
}
