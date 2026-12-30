// [DISCARDED] 데디케이티드 서버(SuperSocket) 레거시 — Steam P2P 전환으로 미사용
//
// using System.IO.Pipelines;
// using System.Net.Sockets;
// using Microsoft.Extensions.ObjectPool;
// using SuperSocket.Connection;
// using SuperSocket.Server.Abstractions;
// using SuperSocket.Server.Abstractions.Connections;
// using SuperSocket.Server.Connection;
//
// namespace Server;
//
// // 기본 ConnectionFactoryBuilder를 대체해 일반 TCP 연결의 출력 파이프 세그먼트만 1KB로 줄인다.
// // 입력 파이프는 SuperSocket 기본 4KB 동작을 유지한다.
// public sealed class SmallOutputPipeConnectionFactoryBuilder : ConnectionFactoryBuilder
// {
//     public SmallOutputPipeConnectionFactoryBuilder(
//         SocketOptionsSetter socketOptionsSetter,
//         IConnectionStreamInitializersFactory connectionStreamInitializersFactory)
//         : base(socketOptionsSetter, connectionStreamInitializersFactory)
//     {
//     }
//
//     public override IConnectionFactory Build(ListenOptions listenOptions, ConnectionOptions connectionOptions)
//     {
//         Console.WriteLine("[Network] output pipe minSegment=1024");
//         return new SmallOutputPipeTcpConnectionFactory(
//             listenOptions, connectionOptions, SocketOptionsSetter, ConnectionStreamInitializersFactory);
//     }
// }
//
// public sealed class SmallOutputPipeTcpConnectionFactory : TcpConnectionFactory
// {
//     private const int OutputPipeSegmentSize = 1024;
//     private const int PipePauseThreshold = 64 * 1024;
//     private const int PipeResumeThreshold = 32 * 1024;
//     private const int DefaultSocketSenderPoolSize = 1000;
//
//     // 기존 new Pipe()의 64KB pause / 32KB resume 기본값은 유지하고 세그먼트 크기만 낮춘다.
//     private static readonly PipeOptions OutputPipeOptions = new(
//         minimumSegmentSize: OutputPipeSegmentSize,
//         pauseWriterThreshold: PipePauseThreshold,
//         resumeWriterThreshold: PipeResumeThreshold);
//
//     private readonly ObjectPool<SocketSender> _socketSenderPool;
//     private readonly bool _hasStreamInitializers;
//
//     public SmallOutputPipeTcpConnectionFactory(
//         ListenOptions listenOptions,
//         ConnectionOptions connectionOptions,
//         Action<Socket> socketOptionsSetter,
//         IConnectionStreamInitializersFactory connectionStreamInitializersFactory)
//         : base(listenOptions, connectionOptions, socketOptionsSetter, connectionStreamInitializersFactory)
//     {
//         _hasStreamInitializers = ConnectionStreamInitializers?.Any() == true;
//         _socketSenderPool = CreateSocketSenderPool(connectionOptions);
//     }
//
//     public override async Task<IConnection> CreateConnection(object connection, CancellationToken cancellationToken)
//     {
//         // TLS/압축 등 stream initializer 경로는 기존 SuperSocket 동작을 그대로 사용한다.
//         if (_hasStreamInitializers)
//         {
//             return await base.CreateConnection(connection, cancellationToken).ConfigureAwait(false);
//         }
//
//         if (connection is not Socket socket)
//         {
//             throw new ArgumentException("TCP 소켓 연결이 아닙니다.", nameof(connection));
//         }
//
//         // ApplySocketOptions는 factory 원본 ConnectionOptions로 먼저 호출한다.
//         // 클론은 출력 Pipe만 새로 생성하고 입력 Pipe와 ReceiveBufferSize는 기본값을 그대로 쓴다.
//         ApplySocketOptions(socket);
//
//         ConnectionOptions options = CloneWithSmallOutputPipe(ConnectionOptions);
//         return new TcpPipeConnection(socket, options, _socketSenderPool);
//     }
//
//     private static ConnectionOptions CloneWithSmallOutputPipe(ConnectionOptions source)
//     {
//         return new()
//         {
//             MaxPackageLength = source.MaxPackageLength,
//             ReceiveBufferSize = source.ReceiveBufferSize,
//             SendBufferSize = source.SendBufferSize,
//             ReadAsDemand = source.ReadAsDemand,
//             ReceiveTimeout = source.ReceiveTimeout,
//             SendTimeout = source.SendTimeout,
//             Logger = source.Logger,
//             Input = source.Input,
//             Output = new Pipe(OutputPipeOptions),
//             Values = source.Values
//         };
//     }
//
//     private static ObjectPool<SocketSender> CreateSocketSenderPool(ConnectionOptions connectionOptions)
//     {
//         int poolSize = DefaultSocketSenderPoolSize;
//
//         if (connectionOptions.Values != null &&
//             connectionOptions.Values.TryGetValue("socketSenderPoolSize", out string? value) &&
//             int.TryParse(value, out int configured) &&
//             configured > 0)
//         {
//             poolSize = configured;
//         }
//
//         return new DefaultObjectPool<SocketSender>(new DefaultPooledObjectPolicy<SocketSender>(), poolSize);
//     }
// }
