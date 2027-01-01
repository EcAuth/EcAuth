using System.Data.Common;
using IdentityProvider.Data;
using IdentityProvider.Models;
using IdentityProvider.Test.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;

namespace IdentityProvider.Test.Data
{
    public class DbInitializerTests : IDisposable
    {
        private readonly EcAuthDbContext _context;
        private readonly Mock<ILogger<DbInitializer>> _mockLogger;
        private readonly Mock<ILoggerFactory> _mockLoggerFactory;

        public DbInitializerTests()
        {
            _context = TestDbContextHelper.CreateInMemoryContext();
            _mockLogger = new Mock<ILogger<DbInitializer>>();
            _mockLoggerFactory = new Mock<ILoggerFactory>();

            // ILoggerFactory がシーダー用ロガーを返すように設定
            _mockLoggerFactory
                .Setup(x => x.CreateLogger(It.IsAny<string>()))
                .Returns(new Mock<ILogger>().Object);
        }

        #region Seeder Execution Order Tests

        [Fact]
        public async Task InitializeAsync_ShouldExecuteSeedersInOrder()
        {
            // Arrange
            var executionOrder = new List<int>();

            var seeder1 = new TestSeeder("Migration1", 300, () => executionOrder.Add(300));
            var seeder2 = new TestSeeder("Migration1", 100, () => executionOrder.Add(100));
            var seeder3 = new TestSeeder("Migration1", 200, () => executionOrder.Add(200));

            // シーダーが実行されるようにマイグレーションを模擬
            // TestableDbInitializer は DbInitializer を継承し、
            // CanConnectAsync と GetAppliedMigrationsAsync をオーバーライドして制御可能
            var seeders = new List<IDbSeeder> { seeder1, seeder2, seeder3 };
            var initializer = new TestableDbInitializer(seeders, _mockLogger.Object, _mockLoggerFactory.Object, new HashSet<string> { "Migration1" });

            var configuration = new ConfigurationBuilder().Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert
            Assert.Equal(3, executionOrder.Count);
            Assert.Equal(100, executionOrder[0]);
            Assert.Equal(200, executionOrder[1]);
            Assert.Equal(300, executionOrder[2]);
        }

        [Fact]
        public async Task InitializeAsync_WithSameOrder_ShouldExecuteInRegistrationOrder()
        {
            // Arrange
            var executionOrder = new List<string>();

            var seeder1 = new TestSeeder("Migration1", 100, () => executionOrder.Add("First"));
            var seeder2 = new TestSeeder("Migration1", 100, () => executionOrder.Add("Second"));

            var seeders = new List<IDbSeeder> { seeder1, seeder2 };
            var initializer = new TestableDbInitializer(seeders, _mockLogger.Object, _mockLoggerFactory.Object, new HashSet<string> { "Migration1" });

            var configuration = new ConfigurationBuilder().Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert
            Assert.Equal(2, executionOrder.Count);
            Assert.Equal("First", executionOrder[0]);
            Assert.Equal("Second", executionOrder[1]);
        }

        #endregion

        #region Migration Check Tests

        [Fact]
        public async Task InitializeAsync_ShouldSkipSeederWhenMigrationNotApplied()
        {
            // Arrange
            var wasExecuted = false;
            var seeder = new TestSeeder("NonExistentMigration", 100, () => wasExecuted = true);

            var seeders = new List<IDbSeeder> { seeder };
            var initializer = new TestableDbInitializer(seeders, _mockLogger.Object, _mockLoggerFactory.Object, new HashSet<string>());

            var configuration = new ConfigurationBuilder().Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert
            Assert.False(wasExecuted);
        }

        [Fact]
        public async Task InitializeAsync_ShouldRunSeederWhenMigrationApplied()
        {
            // Arrange
            var wasExecuted = false;
            var seeder = new TestSeeder("AppliedMigration", 100, () => wasExecuted = true);

            var seeders = new List<IDbSeeder> { seeder };
            var initializer = new TestableDbInitializer(seeders, _mockLogger.Object, _mockLoggerFactory.Object, new HashSet<string> { "AppliedMigration" });

            var configuration = new ConfigurationBuilder().Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert
            Assert.True(wasExecuted);
        }

        [Fact]
        public async Task InitializeAsync_WithMultipleSeeders_ShouldOnlyRunMatchingMigrations()
        {
            // Arrange
            var executedSeeders = new List<string>();

            var seeder1 = new TestSeeder("Migration1", 100, () => executedSeeders.Add("Seeder1"));
            var seeder2 = new TestSeeder("Migration2", 200, () => executedSeeders.Add("Seeder2"));
            var seeder3 = new TestSeeder("Migration3", 300, () => executedSeeders.Add("Seeder3"));

            var seeders = new List<IDbSeeder> { seeder1, seeder2, seeder3 };
            // Only Migration1 and Migration3 are applied
            var appliedMigrations = new HashSet<string> { "Migration1", "Migration3" };
            var initializer = new TestableDbInitializer(seeders, _mockLogger.Object, _mockLoggerFactory.Object, appliedMigrations);

            var configuration = new ConfigurationBuilder().Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert
            Assert.Equal(2, executedSeeders.Count);
            Assert.Contains("Seeder1", executedSeeders);
            Assert.Contains("Seeder3", executedSeeders);
            Assert.DoesNotContain("Seeder2", executedSeeders);
        }

        #endregion

        #region Database Connection Tests

        [Fact]
        public async Task InitializeAsync_WhenDatabaseNotAvailable_ShouldSkipAllSeeders()
        {
            // Arrange
            var wasExecuted = false;
            var seeder = new TestSeeder("Migration1", 100, () => wasExecuted = true);

            var seeders = new List<IDbSeeder> { seeder };
            // canConnect = false をシミュレート
            var initializer = new TestableDbInitializer(
                seeders,
                _mockLogger.Object,
                _mockLoggerFactory.Object,
                new HashSet<string> { "Migration1" },
                canConnect: false);

            var configuration = new ConfigurationBuilder().Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert
            Assert.False(wasExecuted);
        }

        [Fact]
        public async Task InitializeAsync_WhenDatabaseAvailableAfterRetries_ShouldExecuteSeeders()
        {
            // Arrange: 2 回失敗した後に接続確立する
            var wasExecuted = false;
            var seeder = new TestSeeder("Migration1", 100, () => wasExecuted = true);

            var seeders = new List<IDbSeeder> { seeder };
            var initializer = new TestableDbInitializer(
                seeders,
                _mockLogger.Object,
                _mockLoggerFactory.Object,
                new HashSet<string> { "Migration1" },
                canConnectResults: new bool?[] { false, false, true });

            var configuration = new ConfigurationBuilder().Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert: リトライ後にシーダーが実行され、2 回待機している
            Assert.True(wasExecuted);
            Assert.Equal(2, initializer.DelayCount);
        }

        [Fact]
        public async Task InitializeAsync_WhenDatabaseNeverAvailable_ShouldRetryUpToMaxAttempts()
        {
            // Arrange: 常に接続失敗。MaxAttempts=3 に設定
            var wasExecuted = false;
            var seeder = new TestSeeder("Migration1", 100, () => wasExecuted = true);

            var seeders = new List<IDbSeeder> { seeder };
            var initializer = new TestableDbInitializer(
                seeders,
                _mockLogger.Object,
                _mockLoggerFactory.Object,
                new HashSet<string> { "Migration1" },
                canConnect: false);

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DbInitializer:ConnectionRetry:MaxAttempts"] = "3",
                    ["DbInitializer:ConnectionRetry:DelaySeconds"] = "0",
                })
                .Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert: 全リトライ後もスキップ。試行 3 回のうち待機は 2 回
            Assert.False(wasExecuted);
            Assert.Equal(2, initializer.DelayCount);
        }

        [Fact]
        public async Task InitializeAsync_WhenDatabaseNotReady_ShouldLogRetryWarning()
        {
            // Arrange: 1 回失敗後に接続確立
            var seeder = new TestSeeder("Migration1", 100, () => { });

            var seeders = new List<IDbSeeder> { seeder };
            var initializer = new TestableDbInitializer(
                seeders,
                _mockLogger.Object,
                _mockLoggerFactory.Object,
                new HashSet<string> { "Migration1" },
                canConnectResults: new bool?[] { false, true });

            var configuration = new ConfigurationBuilder().Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert: リトライ待機時に Warning ログが出る（AppServiceConsoleLogs で観測可能）
            _mockLogger.Verify(
                x => x.Log(
                    LogLevel.Warning,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("Database not ready")),
                    It.IsAny<Exception>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Once);
        }

        [Fact]
        public async Task InitializeAsync_WhenProbeTimesOut_ShouldTreatAsNotConnectedAndRetry()
        {
            // Arrange: 1 回目は無応答（プローブタイムアウト）、2 回目で接続確立。
            // null は渡されたトークンがキャンセルされるまでハングする挙動を模擬する。
            var wasExecuted = false;
            var seeder = new TestSeeder("Migration1", 100, () => wasExecuted = true);

            var seeders = new List<IDbSeeder> { seeder };
            var initializer = new TestableDbInitializer(
                seeders,
                _mockLogger.Object,
                _mockLoggerFactory.Object,
                new HashSet<string> { "Migration1" },
                canConnectResults: new bool?[] { null, true });

            // プローブタイムアウトを最小値（1 秒）にしてテストを高速化
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DbInitializer:ConnectionRetry:ProbeTimeoutSeconds"] = "1",
                })
                .Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert: プローブタイムアウトは例外を伝播させず未接続扱いにし、リトライ後に成功する
            Assert.True(wasExecuted);
            Assert.Equal(1, initializer.DelayCount);
        }

        [Fact]
        public async Task InitializeAsync_WhenProbeThrowsDbException_ShouldRetryAndExecuteSeeders()
        {
            // Arrange: 1 回目は SqlException 相当（DbException 派生）を投げ、2 回目で接続確立する。
            // EcAuth#562: プローブ中に SqlClient が投げる SqlException も未接続扱いにする。
            var wasExecuted = false;
            var seeder = new TestSeeder("Migration1", 100, () => wasExecuted = true);

            var initializer = new ThrowingDbInitializer(
                new List<IDbSeeder> { seeder },
                _mockLogger.Object,
                _mockLoggerFactory.Object,
                new HashSet<string> { "Migration1" },
                new Exception?[] { new TestDbException("simulated SqlException: Operation cancelled by user"), null });

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DbInitializer:ConnectionRetry:DelaySeconds"] = "0",
                })
                .Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert: 例外は伝播せず、リトライ後にシーダーが実行される
            Assert.True(wasExecuted);
            Assert.Equal(1, initializer.DelayCount);
        }

        [Fact]
        public async Task InitializeAsync_WhenProbeThrowsNonDbException_ShouldRetryAndExecuteSeeders()
        {
            // Arrange: EF Core はトークンのキャンセル後、DbException 以外の例外もそのまま投げる。
            var wasExecuted = false;
            var seeder = new TestSeeder("Migration1", 100, () => wasExecuted = true);

            var initializer = new ThrowingDbInitializer(
                new List<IDbSeeder> { seeder },
                _mockLogger.Object,
                _mockLoggerFactory.Object,
                new HashSet<string> { "Migration1" },
                new Exception?[] { new InvalidOperationException("simulated: connection is closed"), null });

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DbInitializer:ConnectionRetry:DelaySeconds"] = "0",
                })
                .Build();

            // Act
            await initializer.InitializeAsync(_context, configuration);

            // Assert: 例外は伝播せず、リトライ後にシーダーが実行される
            Assert.True(wasExecuted);
            Assert.Equal(1, initializer.DelayCount);
        }

        [Fact]
        public async Task InitializeAsync_WhenProbeThrowsDbExceptionOnEveryAttempt_ShouldSkipSeedersAndContinue()
        {
            var wasExecuted = false;
            var seeder = new TestSeeder("Migration1", 100, () => wasExecuted = true);

            var initializer = new ThrowingDbInitializer(
                new List<IDbSeeder> { seeder },
                _mockLogger.Object,
                _mockLoggerFactory.Object,
                new HashSet<string> { "Migration1" },
                new Exception?[]
                {
                    new TestDbException("simulated SqlException: network down"),
                    new TestDbException("simulated SqlException: network down"),
                    new TestDbException("simulated SqlException: network down"),
                });

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DbInitializer:ConnectionRetry:MaxAttempts"] = "3",
                    ["DbInitializer:ConnectionRetry:DelaySeconds"] = "0",
                })
                .Build();

            // Act: 例外を投げずに戻ること
            await initializer.InitializeAsync(_context, configuration);

            // Assert: 全リトライ後に skip。待機は 2 回
            Assert.False(wasExecuted);
            Assert.Equal(2, initializer.DelayCount);
        }

        [Fact]
        public async Task InitializeAsync_WhenProbeThrowsDbException_ShouldLogWarningWithException()
        {
            var seeder = new TestSeeder("Migration1", 100, () => { });
            var initializer = new ThrowingDbInitializer(
                new List<IDbSeeder> { seeder },
                _mockLogger.Object,
                _mockLoggerFactory.Object,
                new HashSet<string> { "Migration1" },
                new Exception?[] { new TestDbException("simulated SqlException: login failed"), null });

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DbInitializer:ConnectionRetry:DelaySeconds"] = "0",
                })
                .Build();

            await initializer.InitializeAsync(_context, configuration);

            // Warning に例外そのもの（型・メッセージ）が残ること
            _mockLogger.Verify(
                x => x.Log(
                    LogLevel.Warning,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("TestDbException")
                        && v.ToString()!.Contains("simulated SqlException: login failed")),
                    It.IsAny<DbException>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Once);
        }

        #endregion

        #region Error Handling Tests

        [Fact]
        public async Task InitializeAsync_WhenSeederThrows_ShouldPropagateException()
        {
            // Arrange
            var seeder = new TestSeeder("Migration1", 100, () => throw new InvalidOperationException("Test exception"));

            var seeders = new List<IDbSeeder> { seeder };
            var initializer = new TestableDbInitializer(seeders, _mockLogger.Object, _mockLoggerFactory.Object, new HashSet<string> { "Migration1" });

            var configuration = new ConfigurationBuilder().Build();

            // Act & Assert
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                initializer.InitializeAsync(_context, configuration));
        }

        [Fact]
        public async Task InitializeAsync_WhenSeederThrows_ShouldLogError()
        {
            // Arrange
            var seeder = new TestSeeder("Migration1", 100, () => throw new InvalidOperationException("Test exception"));

            var seeders = new List<IDbSeeder> { seeder };
            var initializer = new TestableDbInitializer(seeders, _mockLogger.Object, _mockLoggerFactory.Object, new HashSet<string> { "Migration1" });

            var configuration = new ConfigurationBuilder().Build();

            // Act
            try
            {
                await initializer.InitializeAsync(_context, configuration);
            }
            catch (InvalidOperationException)
            {
                // Expected
            }

            // Assert
            _mockLogger.Verify(
                x => x.Log(
                    LogLevel.Error,
                    It.IsAny<EventId>(),
                    It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("TestSeeder")),
                    It.IsAny<Exception>(),
                    It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
                Times.Once);
        }

        #endregion

        #region Empty Seeders Tests

        [Fact]
        public async Task InitializeAsync_WithNoSeeders_ShouldCompleteSuccessfully()
        {
            // Arrange
            var seeders = new List<IDbSeeder>();
            var initializer = new TestableDbInitializer(seeders, _mockLogger.Object, _mockLoggerFactory.Object, new HashSet<string>());

            var configuration = new ConfigurationBuilder().Build();

            // Act & Assert (should not throw)
            await initializer.InitializeAsync(_context, configuration);
        }

        #endregion

        public void Dispose()
        {
            _context.Dispose();
        }

        #region Test Helpers

        /// <summary>
        /// テスト用のシーダー実装
        /// </summary>
        private class TestSeeder : IDbSeeder
        {
            private readonly Action _onSeed;

            public string RequiredMigration { get; }
            public int Order { get; }

            public TestSeeder(string requiredMigration, int order, Action onSeed)
            {
                RequiredMigration = requiredMigration;
                Order = order;
                _onSeed = onSeed;
            }

            public Task SeedAsync(EcAuthDbContext context, IConfiguration configuration, ILogger logger)
            {
                _onSeed();
                return Task.CompletedTask;
            }
        }

        /// <summary>
        /// テスト用の DbInitializer 実装
        /// DbInitializer を継承し、CanConnectAsync と GetAppliedMigrationsAsync をオーバーライド
        /// </summary>
        private class TestableDbInitializer : DbInitializer
        {
            private readonly HashSet<string> _appliedMigrations;
            // CanConnectAsync の逐次結果。先頭から消費し、尽きたら最後の値を維持する。
            // null はプローブタイムアウト（無応答）を模擬し、渡されたトークンが
            // キャンセルされるまでハングして OperationCanceledException を投げる。
            private readonly Queue<bool?> _canConnectResults;
            private bool _lastCanConnect;

            public int DelayCount { get; private set; }

            public TestableDbInitializer(
                IEnumerable<IDbSeeder> seeders,
                ILogger<DbInitializer> logger,
                ILoggerFactory loggerFactory,
                HashSet<string> appliedMigrations,
                bool canConnect = true)
                : this(seeders, logger, loggerFactory, appliedMigrations, new bool?[] { canConnect })
            {
            }

            public TestableDbInitializer(
                IEnumerable<IDbSeeder> seeders,
                ILogger<DbInitializer> logger,
                ILoggerFactory loggerFactory,
                HashSet<string> appliedMigrations,
                IEnumerable<bool?> canConnectResults) : base(seeders, logger, loggerFactory)
            {
                _appliedMigrations = appliedMigrations;
                _canConnectResults = new Queue<bool?>(canConnectResults);
                _lastCanConnect = false;
            }

            protected override async Task<bool> CanConnectAsync(
                EcAuthDbContext context, CancellationToken cancellationToken = default)
            {
                bool? result = _canConnectResults.Count > 0
                    ? _canConnectResults.Dequeue()
                    : _lastCanConnect;

                if (result is null)
                {
                    // 無応答を模擬: プローブタイムアウト（トークン）で打ち切られるまで待つ
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }

                _lastCanConnect = result ?? false;
                return _lastCanConnect;
            }

            // 実時間の待機を回避しつつ、リトライ回数を検証できるようにする
            protected override Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
            {
                DelayCount++;
                return Task.CompletedTask;
            }

            protected override Task<HashSet<string>> GetAppliedMigrationsAsync(EcAuthDbContext context)
                => Task.FromResult(_appliedMigrations);
        }

        /// <summary>
        /// SqlException 相当の例外を表すテスト用 DbException。
        /// 実 SqlException は Microsoft.Data.SqlClient で公開コンストラクタを持たないため、
        /// 同じ DbException 派生として CanConnectAsync のオーバーライドから投げる。
        /// </summary>
        private sealed class TestDbException : DbException
        {
            public TestDbException(string message) : base(message) { }
        }

        /// <summary>
        /// CanConnectAsync で例外を投げる挙動を模擬するテスト用 DbInitializer。
        /// キューの先頭が例外なら投げ、null またはキューが尽きたら接続可を返す。
        /// </summary>
        private class ThrowingDbInitializer : DbInitializer
        {
            private readonly HashSet<string> _appliedMigrations;
            private readonly Queue<Exception?> _canConnectExceptions;

            public int DelayCount { get; private set; }

            public ThrowingDbInitializer(
                IEnumerable<IDbSeeder> seeders,
                ILogger<DbInitializer> logger,
                ILoggerFactory loggerFactory,
                HashSet<string> appliedMigrations,
                IEnumerable<Exception?> canConnectExceptions) : base(seeders, logger, loggerFactory)
            {
                _appliedMigrations = appliedMigrations;
                _canConnectExceptions = new Queue<Exception?>(canConnectExceptions);
            }

            protected override Task<bool> CanConnectAsync(
                EcAuthDbContext context, CancellationToken cancellationToken = default)
            {
                if (_canConnectExceptions.Count > 0 && _canConnectExceptions.Dequeue() is { } ex)
                {
                    return Task.FromException<bool>(ex);
                }
                return Task.FromResult(true);
            }

            protected override Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken = default)
            {
                DelayCount++;
                return Task.CompletedTask;
            }

            protected override Task<HashSet<string>> GetAppliedMigrationsAsync(EcAuthDbContext context)
                => Task.FromResult(_appliedMigrations);
        }

        #endregion
    }
}
