namespace SimpleDhcp.Core.Services;

/// <summary>
/// SSH 사용자 이름은 명령 인자가 되므로 허용한 글자만 받는다. 앞의 '-'는 옵션으로 읽히고,
/// Windows Terminal은 세미콜론을 명령 구분자로 읽는다.
/// </summary>
public static class SshUser
{
    public const int MaxLength = 64;

    /// <summary>빈 값은 "지정하지 않음"이라 허용한다.</summary>
    public static bool IsValid(string user)
        => user.Length <= MaxLength && !user.StartsWith('-')
           && user.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
