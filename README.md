# Witch-Cant-Cook

2인 협동 요리 게임의 전용 서버, 공유 프로토콜, 부하 테스트 클라이언트입니다.

## 구성

- `Server/` — .NET 9 게임 서버 (SuperSocket 2.0.2, MemoryPack)
- `Protocol/` — 서버/Unity 공유 패킷·직렬화 (netstandard2.1 + net9.0)
- `TestClient/` — 실제 플레이를 재현하는 부하 테스트 봇
- `Benchmarks/` — BenchmarkDotNet 마이크로 벤치마크

## 빌드

```bash
dotnet build Protocol/Protocol.csproj -c Release
dotnet build Server/Server.csproj -c Release
dotnet build TestClient/TestClient.csproj -c Release
dotnet build Benchmarks/Benchmarks.csproj -c Release
```

## 실행

```bash
dotnet run --project Server/Server.csproj
dotnet run --project TestClient/TestClient.csproj -- --host 127.0.0.1 --port 4040 -n 100
```

## 문서

- [포트폴리오](https://app.notion.com/p/43415ab34efe81b49a03ffec139ecf73)
- 서버 구조·동기화·재접속·부하 테스트 문서는 포트폴리오에 정리되어 있습니다.

## 참고

- 서버는 기본 8개 샤드 스레드로 동작하며 `WCC_SHARD_COUNT`로 조정할 수 있습니다.
- 지연 시뮬레이션(`C_SetLatency`)은 Debug 빌드에서만 활성화됩니다.
