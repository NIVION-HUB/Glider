using System.Text.Json;
using System.Text.Json.Serialization;

namespace Glider.Protocol;

public sealed record Envelope
{
    [JsonPropertyName("type")]
    public required string Type { get; init; }

    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("session")]
    public string? Session { get; init; }

    [JsonPropertyName("ts")]
    public double? Ts { get; init; }

    [JsonPropertyName("data")]
    public JsonElement Data { get; init; }
}

public sealed record DisplayInfo
{
    [JsonPropertyName("id")]
    public required uint Id { get; init; }

    [JsonPropertyName("width_pt")]
    public required double WidthPt { get; init; }

    [JsonPropertyName("height_pt")]
    public required double HeightPt { get; init; }

    [JsonPropertyName("scale")]
    public required double Scale { get; init; }

    [JsonPropertyName("origin")]
    public required double[] Origin { get; init; }
}

public sealed record SessionCreate
{
    [JsonPropertyName("client")]
    public string? Client { get; init; }

    [JsonPropertyName("displays")]
    public IReadOnlyList<DisplayInfo>? Displays { get; init; }

    [JsonPropertyName("modes")]
    public required IReadOnlyList<string> Modes { get; init; }

    [JsonPropertyName("mode")]
    public required string Mode { get; init; }

    [JsonPropertyName("input_backend")]
    public string? InputBackend { get; init; }

    [JsonPropertyName("target_app")]
    public string? TargetApp { get; init; }

    [JsonPropertyName("capabilities")]
    public IReadOnlyList<string>? Capabilities { get; init; }

    [JsonPropertyName("drive_consent")]
    public bool? DriveConsent { get; init; }

    [JsonPropertyName("capture")]
    public string? Capture { get; init; }

    [JsonPropertyName("confirmations")]
    public bool? Confirmations { get; init; }

    [JsonPropertyName("platform")]
    public string? Platform { get; init; }

    [JsonPropertyName("app_notes")]
    public bool? AppNotes { get; init; }

    [JsonPropertyName("owner_nonce")]
    public string? OwnerNonce { get; init; }

    [JsonPropertyName("owner_proof")]
    public string? OwnerProof { get; init; }
}

public sealed record SessionCreated
{
    [JsonPropertyName("session")]
    public required string Session { get; init; }

    [JsonPropertyName("brain")]
    public required string Brain { get; init; }

    [JsonPropertyName("provider")]
    public string? Provider { get; init; }

    [JsonPropertyName("decider")]
    public string? Decider { get; init; }

    [JsonPropertyName("stt")]
    public string? Stt { get; init; }

    [JsonPropertyName("routines")]
    public bool? Routines { get; init; }

    [JsonPropertyName("voice_local")]
    public bool? VoiceLocal { get; init; }

    [JsonPropertyName("owner_proof")]
    public string? OwnerProof { get; init; }
}

public sealed record InputTextAppend
{
    [JsonPropertyName("text")]
    public required string Text { get; init; }

    [JsonPropertyName("routine_only")]
    public bool? RoutineOnly { get; init; }

    [JsonPropertyName("replay")]
    public bool? Replay { get; init; }

    [JsonPropertyName("spoken")]
    public bool? Spoken { get; init; }
}

public sealed record EmptyPayload;

public sealed record Point2D
{
    [JsonPropertyName("x")]
    public required double X { get; init; }

    [JsonPropertyName("y")]
    public required double Y { get; init; }
}

public sealed record AxFocus
{
    [JsonPropertyName("role")]
    public required string Role { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("context")]
    public string? Context { get; init; }

    [JsonPropertyName("after_cmd")]
    public string? AfterCmd { get; init; }
}

public sealed record ClientState
{
    [JsonPropertyName("held")]
    public required IReadOnlyList<string> Held { get; init; }

    [JsonPropertyName("frontmost_app")]
    public string? FrontmostApp { get; init; }

    [JsonPropertyName("frontmost_bundle")]
    public string? FrontmostBundle { get; init; }

    [JsonPropertyName("pointer")]
    public required Point2D Pointer { get; init; }

    [JsonPropertyName("drive_consent")]
    public bool? DriveConsent { get; init; }

    [JsonPropertyName("ax_focus")]
    public AxFocus? AxFocus { get; init; }

    [JsonPropertyName("frames_held")]
    public string? FramesHeld { get; init; }

    [JsonPropertyName("frames_held_since")]
    public double? FramesHeldSince { get; init; }
}

public sealed record FrameMeta
{
    [JsonPropertyName("seq")]
    public required uint Seq { get; init; }

    [JsonPropertyName("width")]
    public int? Width { get; init; }

    [JsonPropertyName("height")]
    public int? Height { get; init; }

    [JsonPropertyName("display")]
    public uint? Display { get; init; }

    [JsonPropertyName("scale")]
    public double? Scale { get; init; }

    [JsonPropertyName("changed_rect")]
    public int[]? ChangedRect { get; init; }

    [JsonPropertyName("region")]
    public double[]? Region { get; init; }

    [JsonPropertyName("windows")]
    public int? Windows { get; init; }

    [JsonPropertyName("captured")]
    public double? Captured { get; init; }
}

public sealed record TargetPoint
{
    [JsonPropertyName("x")]
    public required double X { get; init; }

    [JsonPropertyName("y")]
    public required double Y { get; init; }

    [JsonPropertyName("display")]
    public uint? Display { get; init; }
}

public sealed record ElementRef
{
    [JsonPropertyName("table")]
    public required string Table { get; init; }

    [JsonPropertyName("n")]
    public required int N { get; init; }
}

public sealed record CopiedImage
{
    [JsonPropertyName("png")]
    public required string Png { get; init; }

    [JsonPropertyName("width")]
    public int? Width { get; init; }

    [JsonPropertyName("height")]
    public int? Height { get; init; }
}

public sealed record WireCommand
{
    [JsonPropertyName("cmd_id")]
    public required string CmdId { get; init; }

    [JsonPropertyName("line")]
    public required string Line { get; init; }

    [JsonPropertyName("seq")]
    public uint? Seq { get; init; }

    [JsonPropertyName("frame_seq")]
    public uint? FrameSeq { get; init; }

    [JsonPropertyName("mode")]
    public string? Mode { get; init; }

    [JsonPropertyName("target")]
    public TargetPoint? Target { get; init; }

    [JsonPropertyName("element")]
    public ElementRef? Element { get; init; }

    [JsonPropertyName("ax_only")]
    public bool? AxOnly { get; init; }

    [JsonPropertyName("image")]
    public CopiedImage? Image { get; init; }
}

public sealed record CommandsEvent
{
    [JsonPropertyName("cmds")]
    public required IReadOnlyList<WireCommand> Cmds { get; init; }

    [JsonPropertyName("turn")]
    public string? Turn { get; init; }

    [JsonPropertyName("frame_seq")]
    public uint? FrameSeq { get; init; }
}

public sealed record CommandResult
{
    [JsonPropertyName("cmd_id")]
    public required string CmdId { get; init; }

    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    [JsonPropertyName("at")]
    public required double At { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("observed")]
    public Dictionary<string, object?>? Observed { get; init; }
}

public sealed record CommandResults
{
    [JsonPropertyName("results")]
    public required IReadOnlyList<CommandResult> Results { get; init; }
}

public sealed record InputNack
{
    [JsonPropertyName("scope")]
    public required string Scope { get; init; }

    [JsonPropertyName("cmd_ids")]
    public required IReadOnlyList<string> CmdIds { get; init; }

    [JsonPropertyName("released")]
    public required IReadOnlyList<string> Released { get; init; }
}

public sealed record SafetyEvent
{
    [JsonPropertyName("cmd_id")]
    public required string CmdId { get; init; }

    [JsonPropertyName("risk")]
    public double? Risk { get; init; }

    [JsonPropertyName("outcome")]
    public string? Outcome { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    [JsonPropertyName("target")]
    public TargetPoint? Target { get; init; }

    [JsonPropertyName("frame_seq")]
    public uint? FrameSeq { get; init; }

    [JsonPropertyName("withdrawn")]
    public bool? Withdrawn { get; init; }
}

public sealed record ConfirmRequest
{
    [JsonPropertyName("confirm_id")]
    public required string ConfirmId { get; init; }

    [JsonPropertyName("cmd_id")]
    public string? CmdId { get; init; }

    [JsonPropertyName("summary")]
    public required string Summary { get; init; }

    [JsonPropertyName("countdown_s")]
    public required double CountdownS { get; init; }
}

public sealed record ConfirmReply
{
    [JsonPropertyName("confirm_id")]
    public required string ConfirmId { get; init; }

    [JsonPropertyName("approved")]
    public required bool Approved { get; init; }
}

public sealed record LabelUpdated
{
    [JsonPropertyName("label")]
    public required string Label { get; init; }

    [JsonPropertyName("detail")]
    public string? Detail { get; init; }
}

public sealed record SayEvent
{
    [JsonPropertyName("text")]
    public required string Text { get; init; }
}

public sealed record TaskUpdated
{
    [JsonPropertyName("task_id")]
    public required JsonElement TaskId { get; init; }

    [JsonPropertyName("state")]
    public required string State { get; init; }

    [JsonPropertyName("title")]
    public required string Title { get; init; }

    [JsonPropertyName("notes")]
    public JsonElement? Notes { get; init; }

    [JsonPropertyName("routine")]
    public JsonElement? Routine { get; init; }

    [JsonPropertyName("origin")]
    public string? Origin { get; init; }
}

public sealed record ErrorEvent
{
    [JsonPropertyName("code")]
    public required string Code { get; init; }

    [JsonPropertyName("message")]
    public required string Message { get; init; }

    [JsonPropertyName("speech_fallback")]
    public bool? SpeechFallback { get; init; }
}

public sealed record AxQuery
{
    [JsonPropertyName("query_id")]
    public required string QueryId { get; init; }

    [JsonPropertyName("app")]
    public string? App { get; init; }
}

public sealed record AxElementInfo
{
    [JsonPropertyName("n")]
    public int? N { get; init; }

    [JsonPropertyName("role")]
    public required string Role { get; init; }

    [JsonPropertyName("title")]
    public string? Title { get; init; }

    [JsonPropertyName("label")]
    public string? Label { get; init; }

    [JsonPropertyName("placeholder")]
    public string? Placeholder { get; init; }

    [JsonPropertyName("id")]
    public string? Id { get; init; }

    [JsonPropertyName("value")]
    public string? Value { get; init; }

    [JsonPropertyName("enabled")]
    public bool? Enabled { get; init; }

    [JsonPropertyName("help")]
    public string? Help { get; init; }

    [JsonPropertyName("ancestor")]
    public string? Ancestor { get; init; }

    [JsonPropertyName("dialog")]
    public string? Dialog { get; init; }

    [JsonPropertyName("layer")]
    public string? Layer { get; init; }

    [JsonPropertyName("x")]
    public required int X { get; init; }

    [JsonPropertyName("y")]
    public required int Y { get; init; }

    [JsonPropertyName("w")]
    public required int W { get; init; }

    [JsonPropertyName("h")]
    public required int H { get; init; }
}

public sealed record AxResult
{
    [JsonPropertyName("query_id")]
    public required string QueryId { get; init; }

    [JsonPropertyName("app")]
    public string? App { get; init; }

    [JsonPropertyName("elements")]
    public required IReadOnlyList<AxElementInfo> Elements { get; init; }

    [JsonPropertyName("windows")]
    public IReadOnlyList<int[]>? Windows { get; init; }

    [JsonPropertyName("frame")]
    public int[]? Frame { get; init; }
}

public sealed record AxElements
{
    [JsonPropertyName("table")]
    public required string Table { get; init; }

    [JsonPropertyName("frame_seq")]
    public required uint FrameSeq { get; init; }

    [JsonPropertyName("frame")]
    public required int[] Frame { get; init; }

    [JsonPropertyName("elements")]
    public IReadOnlyList<AxElementInfo>? Elements { get; init; }

    [JsonPropertyName("truncated")]
    public bool? Truncated { get; init; }

    [JsonPropertyName("unchanged")]
    public bool? Unchanged { get; init; }
}

public sealed record AnswerInsert
{
    [JsonPropertyName("text")]
    public required string Text { get; init; }
}

public sealed record MemorySet
{
    [JsonPropertyName("text")]
    public required string Text { get; init; }
}

public sealed record TaskAction
{
    [JsonPropertyName("task_id")]
    public required JsonElement TaskId { get; init; }
}

public sealed record ClockReport
{
    [JsonPropertyName("cmd_id")]
    public required string CmdId { get; init; }

    [JsonPropertyName("obs")]
    public double? Obs { get; init; }

    [JsonPropertyName("net")]
    public double? Net { get; init; }

    [JsonPropertyName("inf")]
    public double? Inf { get; init; }

    [JsonPropertyName("line")]
    public double? Line { get; init; }

    [JsonPropertyName("disp")]
    public double? Disp { get; init; }

    [JsonPropertyName("app")]
    public double? App { get; init; }

    [JsonPropertyName("fb")]
    public double? Fb { get; init; }
}
