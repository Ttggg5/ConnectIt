using System.Net;
using ConnectIt.Wpf.Services;

namespace ConnectIt.Tests;

public class FileTransferTests : IDisposable
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

    private readonly ConnectionService _acceptor = new();
    private readonly ConnectionService _initiator = new();

    private readonly string _tempDirectory =
        Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "ConnectItTests-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        _acceptor.Dispose();
        _initiator.Dispose();

        try
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
        catch
        {
            // 測試環境清不掉暫存目錄不影響測試結果本身。
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }

    /// <summary>建立好初始端/接受端之間的連線,兩邊都進入已連線狀態。</summary>
    private async Task ConnectAsync()
    {
        var port = _acceptor.StartListening();
        _acceptor.ConnectionRequested += (_, e) => e.Respond(true);

        var accepted = await _initiator.RequestConnectionAsync(IPAddress.Loopback, port, "Initiator", "Acceptor");

        Assert.True(accepted);
        Assert.True(await WaitUntilAsync(() => _acceptor.IsConnected, WaitTimeout));
    }

    private string CreateTempSourceFile(string fileName, int sizeInBytes)
    {
        var path = Path.Combine(_tempDirectory, "src-" + fileName);
        var bytes = new byte[sizeInBytes];
        new Random(42).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string CreateDownloadFolder(string suffix)
    {
        return Directory.CreateDirectory(Path.Combine(_tempDirectory, "download-" + suffix)).FullName;
    }

    [Fact]
    public async Task SendFileAsync_WhenAccepted_DeliversIdenticalFileToReceiver()
    {
        await ConnectAsync();

        var sourcePath = CreateTempSourceFile("hello.txt", 12_345);
        var downloadFolder = CreateDownloadFolder("happy");

        _acceptor.FileOffered += (_, e) => _acceptor.RespondToFileOffer(e.TransferId, true, downloadFolder);

        FileTransferEndedEventArgs? senderEnded = null;
        FileTransferEndedEventArgs? receiverEnded = null;
        _initiator.FileTransferEnded += (_, e) => senderEnded = e;
        _acceptor.FileTransferEnded += (_, e) => receiverEnded = e;

        await _initiator.Sessions.Single().SendFileAsync(sourcePath);

        Assert.True(await WaitUntilAsync(() => senderEnded != null && receiverEnded != null, WaitTimeout));

        Assert.Equal(FileTransferEndReason.Completed, senderEnded!.Reason);
        Assert.Equal(FileTransferEndReason.Completed, receiverEnded!.Reason);
        Assert.Equal(FileTransferDirection.Sending, senderEnded.Direction);
        Assert.Equal(FileTransferDirection.Receiving, receiverEnded.Direction);

        Assert.NotNull(receiverEnded.SavedFilePath);
        Assert.True(File.Exists(receiverEnded.SavedFilePath));
        Assert.Equal(File.ReadAllBytes(sourcePath), File.ReadAllBytes(receiverEnded.SavedFilePath!));
    }

    [Fact]
    public async Task SendFileAsync_EmptyFile_CompletesOnBothSides()
    {
        await ConnectAsync();

        var sourcePath = CreateTempSourceFile("empty.wav", 0);
        var downloadFolder = CreateDownloadFolder("empty");

        _acceptor.FileOffered += (_, e) => _acceptor.RespondToFileOffer(e.TransferId, true, downloadFolder);

        FileTransferEndedEventArgs? senderEnded = null;
        FileTransferEndedEventArgs? receiverEnded = null;
        _initiator.FileTransferEnded += (_, e) => senderEnded = e;
        _acceptor.FileTransferEnded += (_, e) => receiverEnded = e;

        await _initiator.Sessions.Single().SendFileAsync(sourcePath);

        Assert.True(await WaitUntilAsync(() => senderEnded != null && receiverEnded != null, WaitTimeout));
        Assert.Equal(FileTransferEndReason.Completed, senderEnded!.Reason);
        Assert.Equal(FileTransferEndReason.Completed, receiverEnded!.Reason);
        Assert.True(File.Exists(receiverEnded.SavedFilePath));
        Assert.Equal(0, new FileInfo(receiverEnded.SavedFilePath!).Length);
    }

    [Fact]
    public async Task SendFileAsync_WhenRejected_SenderGetsRejectedAndNothingIsSaved()
    {
        await ConnectAsync();

        var sourcePath = CreateTempSourceFile("secret.txt", 1024);
        var downloadFolder = CreateDownloadFolder("reject");

        _acceptor.FileOffered += (_, e) => _acceptor.RespondToFileOffer(e.TransferId, false, downloadFolder);

        FileTransferEndedEventArgs? senderEnded = null;
        _initiator.FileTransferEnded += (_, e) => senderEnded = e;

        await _initiator.Sessions.Single().SendFileAsync(sourcePath);

        Assert.True(await WaitUntilAsync(() => senderEnded != null, WaitTimeout));
        Assert.Equal(FileTransferEndReason.Rejected, senderEnded!.Reason);
        Assert.Empty(Directory.GetFiles(downloadFolder));
    }

    [Fact]
    public async Task CancelFileTransfer_MidTransfer_EndsOnBothSidesAndDeletesPartialFile()
    {
        await ConnectAsync();

        // 用夠大的檔案(遠大於單一區塊)確保在第一個進度事件時傳輸還沒完成,取消才有意義。
        var sourcePath = CreateTempSourceFile("big.bin", 5 * 1024 * 1024);
        var downloadFolder = CreateDownloadFolder("cancel");
        var expectedDestinationPath = Path.Combine(downloadFolder, "big.bin");

        _acceptor.FileOffered += (_, e) => _acceptor.RespondToFileOffer(e.TransferId, true, downloadFolder);

        FileTransferEndedEventArgs? senderEnded = null;
        FileTransferEndedEventArgs? receiverEnded = null;
        _initiator.FileTransferEnded += (_, e) => senderEnded = e;
        _acceptor.FileTransferEnded += (_, e) => receiverEnded = e;

        var cancelled = false;
        _initiator.FileTransferProgress += (_, _) =>
        {
            if (!cancelled)
            {
                cancelled = true;
                _initiator.Sessions.Single().CancelFileTransfer();
            }
        };

        await _initiator.Sessions.Single().SendFileAsync(sourcePath);

        Assert.True(await WaitUntilAsync(() => senderEnded != null && receiverEnded != null, WaitTimeout));

        Assert.Equal(FileTransferEndReason.Cancelled, senderEnded!.Reason);
        Assert.Equal(FileTransferEndReason.CancelledByRemote, receiverEnded!.Reason);
        Assert.True(await WaitUntilAsync(() => !File.Exists(expectedDestinationPath), WaitTimeout));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelFileTransfer_WhileChunksAreInFlight_KeepsConnectionUsable(bool receiverCancels)
    {
        await ConnectAsync();

        // 取消時傳送端常常正卡在寫一個區塊的中途;以前取消會打斷那次寫入,對方收到半個訊框,整條連線就斷了。
        var sourcePath = CreateTempSourceFile("big.bin", 32 * 1024 * 1024);
        var downloadFolder = CreateDownloadFolder("cancel-inflight-" + receiverCancels);

        _acceptor.FileOffered += (_, e) => _acceptor.RespondToFileOffer(e.TransferId, true, downloadFolder);

        FileTransferEndedEventArgs? senderEnded = null;
        FileTransferEndedEventArgs? receiverEnded = null;
        _initiator.FileTransferEnded += (_, e) => senderEnded = e;
        _acceptor.FileTransferEnded += (_, e) => receiverEnded = e;

        var cancelling = 0;
        var cancellingSide = receiverCancels ? _acceptor : _initiator;
        cancellingSide.FileTransferProgress += (_, e) =>
        {
            // 收到一些內容後,從另一條執行緒取消(不在傳送迴圈本身裡面,才會撞上進行中的寫入)。
            if (e.BytesTransferred > 1024 * 1024 && Interlocked.Exchange(ref cancelling, 1) == 0)
            {
                _ = Task.Run(() => cancellingSide.Sessions.Single().CancelFileTransfer());
            }
        };

        await _initiator.Sessions.Single().SendFileAsync(sourcePath);
        Assert.True(await WaitUntilAsync(() => senderEnded != null && receiverEnded != null, WaitTimeout));

        // 等一下,讓取消之後還在路上的區塊都送完/被丟掉,再確認連線還在、而且還能正常傳下一個檔案。
        await Task.Delay(500);
        Assert.True(_initiator.IsConnected);
        Assert.True(_acceptor.IsConnected);

        senderEnded = null;
        receiverEnded = null;
        var secondPath = CreateTempSourceFile("after-cancel.bin", 300_000);
        await _initiator.Sessions.Single().SendFileAsync(secondPath);

        Assert.True(await WaitUntilAsync(() => senderEnded != null && receiverEnded != null, WaitTimeout));
        Assert.Equal(FileTransferEndReason.Completed, senderEnded!.Reason);
        Assert.Equal(FileTransferEndReason.Completed, receiverEnded!.Reason);
        Assert.Equal(File.ReadAllBytes(secondPath), File.ReadAllBytes(receiverEnded.SavedFilePath!));
    }

    [Fact]
    public async Task SendFileAsync_WhileAnotherTransferIsActive_IsAutoRejectedWithoutDisturbingTheFirst()
    {
        await ConnectAsync();

        var firstSourcePath = CreateTempSourceFile("first.bin", 3 * 1024 * 1024);
        var secondSourcePath = CreateTempSourceFile("second.txt", 512);
        var downloadFolder = CreateDownloadFolder("busy");

        _acceptor.FileOffered += (_, e) => _acceptor.RespondToFileOffer(e.TransferId, true, downloadFolder);

        FileTransferEndedEventArgs? firstSenderEnded = null;
        _initiator.FileTransferEnded += (_, e) => firstSenderEnded = e;

        // 本機 loopback 傳 3MB 只要幾毫秒,可能在輪詢看到「傳輸中」之前就傳完了。收到第一個區塊時先卡住接收端的讀取迴圈,
        // 確保送第二個檔案時第一個一定還在傳(對方讀不動,傳送端也會跟著塞住)。
        using var firstChunkArrived = new ManualResetEventSlim();
        using var releaseReceiver = new ManualResetEventSlim();
        _acceptor.FileTransferProgress += (_, _) =>
        {
            if (!firstChunkArrived.IsSet)
            {
                firstChunkArrived.Set();
                releaseReceiver.Wait(WaitTimeout);
            }
        };

        await _initiator.Sessions.Single().SendFileAsync(firstSourcePath);

        // 等到接收端真的已經在收(收到 offer、接受,而且開始收到內容)之後,再嘗試送出第二個檔案。
        Assert.True(await Task.Run(() => firstChunkArrived.Wait(WaitTimeout)));
        Assert.True(_acceptor.IsFileTransferActive);

        await _initiator.Sessions.Single().SendFileAsync(secondSourcePath);
        releaseReceiver.Set();

        Assert.True(await WaitUntilAsync(() => firstSenderEnded != null, WaitTimeout));
        Assert.Equal(FileTransferEndReason.Completed, firstSenderEnded!.Reason);
        Assert.DoesNotContain("second.txt", Directory.GetFiles(downloadFolder).Select(Path.GetFileName));
    }

    [Fact]
    public async Task SendFileAsync_WhenDestinationFileNameAlreadyExists_SavesWithDeduplicatedName()
    {
        await ConnectAsync();

        var sourcePath = CreateTempSourceFile("report.txt", 2048);
        var downloadFolder = CreateDownloadFolder("dedupe");
        var existingPath = Path.Combine(downloadFolder, Path.GetFileName(sourcePath));
        File.WriteAllText(existingPath, "already here");

        _acceptor.FileOffered += (_, e) => _acceptor.RespondToFileOffer(e.TransferId, true, downloadFolder);

        FileTransferEndedEventArgs? receiverEnded = null;
        _acceptor.FileTransferEnded += (_, e) => receiverEnded = e;

        await _initiator.Sessions.Single().SendFileAsync(sourcePath);

        Assert.True(await WaitUntilAsync(() => receiverEnded != null, WaitTimeout));
        Assert.Equal(FileTransferEndReason.Completed, receiverEnded!.Reason);
        Assert.NotNull(receiverEnded.SavedFilePath);
        var expectedDedupedName = $"{Path.GetFileNameWithoutExtension(sourcePath)} (1){Path.GetExtension(sourcePath)}";
        Assert.NotEqual(existingPath, receiverEnded.SavedFilePath);
        Assert.Equal(expectedDedupedName, Path.GetFileName(receiverEnded.SavedFilePath));
        Assert.Equal("already here", File.ReadAllText(existingPath));
    }
}
