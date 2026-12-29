#if !NET5_0_OR_GREATER

using System.ComponentModel;

namespace System.Runtime.CompilerServices;

// netstandard2.1 대상에서 C# 9 init 전용 세터를 지원하기 위한 컴파일러 폴리필
[EditorBrowsable(EditorBrowsableState.Never)]
internal static class IsExternalInit
{
}

#endif
