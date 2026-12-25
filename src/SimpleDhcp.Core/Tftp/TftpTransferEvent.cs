using System.Net;

namespace SimpleDhcp.Core.Tftp;

public enum TftpTransferState { Started, Progress, Completed, Failed }

/// <summary>
/// 전송 하나의 상태. 문장은 화면이 만든다. 같은 전송은 Id가 같고, 열지 못한 요청은 Failed만 온다.
/// </summary>
/// <param name="FileName">장비가 요청한 이름을 표시용으로 정리한 것.</param>
/// <param name="Bytes">확인된 자료의 바이트. netascii는 변환된 크기다.</param>
/// <param name="TotalBytes">전체 크기. 모르면 null.</param>
/// <param name="ErrorCode">Failed일 때만.</param>
public sealed record TftpTransferEvent(
    long Id, TftpTransferState State, IPEndPoint Remote, bool IsWrite, string FileName,
    long Bytes, long? TotalBytes, TimeSpan Elapsed, string? ErrorCode, IReadOnlyList<string> ErrorArgs);
