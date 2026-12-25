using System.Runtime.InteropServices;

// 관리자 프로세스가 사용자가 쓸 수 있는 폴더(단일 파일을 푼 곳, 실행 파일 옆)의 DLL을 먼저 불러오지 않게 한다
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
