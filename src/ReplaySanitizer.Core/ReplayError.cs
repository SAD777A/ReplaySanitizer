using System;

namespace ReplaySanitizer.Core;

public enum ReplayErrorKind
{
    Error,
    NotReplay,
    Detect,
    Verify,
    JobTemplate,
    InvalidArgs,
    Exists,
    Io,
}

/// <summary>
/// 脱敏与探测异常。所有消息必须仅包含安全描述，不得包含原始玩家姓名、CID、AccountId 或未打码路径。
/// </summary>
public sealed class ReplayException : Exception
{
    public ReplayException(ReplayErrorKind kind, string message)
        : base(message)
    {
        this.Kind = kind;
    }

    public ReplayErrorKind Kind { get; }

    public string KindCode => this.Kind switch
    {
        ReplayErrorKind.NotReplay => "not_replay",
        ReplayErrorKind.Detect => "detect",
        ReplayErrorKind.Verify => "verify",
        ReplayErrorKind.JobTemplate => "job_template",
        ReplayErrorKind.InvalidArgs => "invalid_args",
        ReplayErrorKind.Exists => "exists",
        ReplayErrorKind.Io => "io",
        _ => "error",
    };
}
