namespace SimpleDhcp.Core.Storage;

/// <summary>파일 교체. 임시 파일에 쓴 뒤 대상으로 바꿔서 반쯤 쓰인 파일이 남지 않게 한다.</summary>
public static class FileUtil
{
    /// <summary>
    /// 같은 폴더의 temp를 dest로 바꾼다. 이름 바꾸기 한 번이라 대상이 사라지는 순간이 없다.
    /// 실패하면 IOException 계열이나 UnauthorizedAccessException을 던진다.
    /// </summary>
    public static void ReplaceAtomic(string temp, string dest) => File.Move(temp, dest, overwrite: true);
}
