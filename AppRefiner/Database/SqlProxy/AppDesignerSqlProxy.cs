using System.Runtime.InteropServices;

namespace AppRefiner.Database.SqlProxy
{
    /// <summary>
    /// Connects a <see cref="SqlProxy"/> to the hook inside an App Designer process: anonymous pipes whose far ends are
    /// duplicated into App Designer, handed to the hook with <c>WM_AR_SQLPROXY_ATTACH</c>.
    /// </summary>
    public static class AppDesignerSqlProxy
    {
        /// <summary>
        /// Creates anonymous pipes, duplicates the hook ends into the App Designer process,
        /// and sends WM_AR_SQLPROXY_ATTACH. Returns null on failure.
        /// </summary>
        public static SqlProxy? TryAttach(AppDesignerProcess process)
        {
            if (process == null)
            {
                return null;
            }

            if (process.ProcessHandle == IntPtr.Zero || process.MainThreadId == 0)
            {
                Debug.Log("SqlProxy.TryAttach: process handle or main thread missing");
                return null;
            }

            if (!WinApi.CreatePipe(out var reqReadLocal, out var reqWriteLocal, IntPtr.Zero, 0))
            {
                Debug.Log($"SqlProxy.TryAttach: CreatePipe request failed err={Marshal.GetLastWin32Error()}");
                return null;
            }

            if (!WinApi.CreatePipe(out var respReadLocal, out var respWriteLocal, IntPtr.Zero, 0))
            {
                Debug.Log($"SqlProxy.TryAttach: CreatePipe response failed err={Marshal.GetLastWin32Error()}");
                WinApi.CloseHandle(reqReadLocal);
                WinApi.CloseHandle(reqWriteLocal);
                return null;
            }

            IntPtr remoteReqRead = IntPtr.Zero;
            IntPtr remoteRespWrite = IntPtr.Zero;
            IntPtr currentProcess = WinApi.GetCurrentProcess();

            try
            {
                if (!WinApi.DuplicateHandle(
                        currentProcess, reqReadLocal,
                        process.ProcessHandle, out remoteReqRead,
                        0, false, WinApi.DUPLICATE_SAME_ACCESS))
                {
                    Debug.Log($"SqlProxy.TryAttach: DuplicateHandle request read failed err={Marshal.GetLastWin32Error()}");
                    return null;
                }

                if (!WinApi.DuplicateHandle(
                        currentProcess, respWriteLocal,
                        process.ProcessHandle, out remoteRespWrite,
                        0, false, WinApi.DUPLICATE_SAME_ACCESS))
                {
                    Debug.Log($"SqlProxy.TryAttach: DuplicateHandle response write failed err={Marshal.GetLastWin32Error()}");
                    return null;
                }

                // Local ends only needed by the remote side — close them here.
                WinApi.CloseHandle(reqReadLocal);
                reqReadLocal = IntPtr.Zero;
                WinApi.CloseHandle(respWriteLocal);
                respWriteLocal = IntPtr.Zero;

                var channel = new PipeChannel(
                    new SafePipeHandle(reqWriteLocal, ownsHandle: true),
                    new SafePipeHandle(respReadLocal, ownsHandle: true));
                var proxy = new SqlProxy(channel);
                reqWriteLocal = IntPtr.Zero;
                respReadLocal = IntPtr.Zero;

                var attach = new SqlProxyAttachInfo
                {
                    Magic = SqlProxyProtocol.Magic,
                    Version = SqlProxyProtocol.Version,
                    StructSize = (uint)SqlProxyProtocol.AttachInfoSize,
                    Flags = 0,
                    RequestReadHandle = unchecked((ulong)remoteReqRead.ToInt64()),
                    ResponseWriteHandle = unchecked((ulong)remoteRespWrite.ToInt64()),
                };

                // Handles are now owned by the hook after a successful attach message;
                // do not CloseHandle the remote values from this process.
                remoteReqRead = IntPtr.Zero;
                remoteRespWrite = IntPtr.Zero;

                byte[] attachBytes = SqlProxy.StructureToBytes(attach);
                channel.AttachBuffer = new RemoteBuffer(
                    process.ProcessHandle, process.ProcessId, "SqlProxyAttach", (uint)attachBytes.Length);
                if (channel.AttachBuffer.Write(attachBytes) == null)
                {
                    Debug.Log("SqlProxy.TryAttach: failed to write attach struct to remote process");
                    proxy.Dispose();
                    return null;
                }

                // Prefer synchronous SendMessage to the subclassed main window for a return value.
                bool attached = false;
                if (process.MainWindowHandle != IntPtr.Zero && WinApi.IsWindow(process.MainWindowHandle))
                {
                    IntPtr result = WinApi.SendMessage(
                        process.MainWindowHandle,
                        (int)SqlProxyProtocol.WM_AR_SQLPROXY_ATTACH,
                        channel.AttachBuffer.Address,
                        (IntPtr)SqlProxyProtocol.AttachInfoSize);
                    attached = result != IntPtr.Zero;
                    Debug.Log($"SqlProxy.TryAttach: SendMessage ATTACH returned 0x{result.ToInt64():X}");
                }

                if (!attached)
                {
                    // Fallback: post to the UI thread (no return value); verify with Ping.
                    bool posted = EventHookInstallerPostThreadMessage(
                        process.MainThreadId,
                        SqlProxyProtocol.WM_AR_SQLPROXY_ATTACH,
                        channel.AttachBuffer.Address,
                        (IntPtr)SqlProxyProtocol.AttachInfoSize);
                    if (!posted)
                    {
                        Debug.Log($"SqlProxy.TryAttach: PostThreadMessage failed err={Marshal.GetLastWin32Error()}");
                        proxy.Dispose();
                        return null;
                    }

                    // Brief settle for the hook to start the IO thread.
                    Thread.Sleep(50);
                    try
                    {
                        var pong = proxy.Ping(CancellationToken.None);
                        attached = pong.Status == SqlProxyStatus.Ok;
                    }
                    catch (Exception ex)
                    {
                        Debug.Log($"SqlProxy.TryAttach: Ping after post failed: {ex.Message}");
                        attached = false;
                    }
                }

                if (!attached)
                {
                    Debug.Log("SqlProxy.TryAttach: hook did not accept attach");
                    proxy.Dispose();
                    return null;
                }

                Debug.Log($"SqlProxy.TryAttach: success for process {process.ProcessId}");
                return proxy;
            }
            finally
            {
                if (reqReadLocal != IntPtr.Zero) WinApi.CloseHandle(reqReadLocal);
                if (reqWriteLocal != IntPtr.Zero) WinApi.CloseHandle(reqWriteLocal);
                if (respReadLocal != IntPtr.Zero) WinApi.CloseHandle(respReadLocal);
                if (respWriteLocal != IntPtr.Zero) WinApi.CloseHandle(respWriteLocal);
                // If we failed after duplicating but before ownership transfer, we cannot
                // easily close remote handles without a remote CloseHandle; attach failure
                // leaves them for process exit. Successful attach transfers ownership to the hook.
            }
        }

        private static bool EventHookInstallerPostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam)
        {
            return Events.EventHookInstaller.PostThreadMessage(threadId, msg, wParam, lParam);
        }

        /// <summary>
        /// The local pipe ends. On the UI (STA) thread, blocking IO runs on a worker while this thread dispatches only
        /// cross-thread SendMessage, so App Designer can finish nested sends while the proxy waits for its pump.
        /// </summary>
        private sealed class PipeChannel : ISqlProxyChannel
        {
            private SafePipeHandle? requestWrite;
            private SafePipeHandle? responseRead;

            public PipeChannel(SafePipeHandle requestWrite, SafePipeHandle responseRead)
            {
                this.requestWrite = requestWrite;
                this.responseRead = responseRead;
            }

            /// <summary>The attach struct in App Designer's memory, freed with the channel.</summary>
            public RemoteBuffer? AttachBuffer { get; set; }

            public void Write(byte[] data) =>
                WriteAll((requestWrite ?? throw new ObjectDisposedException(nameof(PipeChannel))).DangerousGetHandle(), data);

            public byte[] Read(int size) =>
                ReadAll((responseRead ?? throw new ObjectDisposedException(nameof(PipeChannel))).DangerousGetHandle(), size);

            public void Dispose()
            {
                try { requestWrite?.Dispose(); } catch { /* ignore */ }
                requestWrite = null;
                try { responseRead?.Dispose(); } catch { /* ignore */ }
                responseRead = null;
                try { AttachBuffer?.Free(); } catch { /* ignore */ }
                AttachBuffer = null;
            }
        }

        private static void WriteAll(IntPtr handle, byte[] data)
        {
            // Anonymous pipes are not overlapped. On the UI STA thread we must not block
            // inside WriteFile: the hook's PostThreadMessage(PUMP) path needs this thread
            // able to complete cross-thread SendMessage from App Designer (otherwise the
            // AD UI thread can stall inside Sam* and never run the pump → deadlock).
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                RunPipeIoWithSentMessageDispatch(() => WriteAllBlocking(handle, data));
                return;
            }

            WriteAllBlocking(handle, data);
        }

        private static void WriteAllBlocking(IntPtr handle, byte[] data)
        {
            int offset = 0;
            while (offset < data.Length)
            {
                if (!WinApi.WriteFile(handle, data, offset, data.Length - offset, out int written) || written <= 0)
                {
                    throw new IOException($"SqlProxy WriteFile failed err={Marshal.GetLastWin32Error()}");
                }
                offset += written;
            }
        }

        private static byte[] ReadAll(IntPtr handle, int size)
        {
            if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            {
                return RunPipeIoWithSentMessageDispatch(() => ReadAllBlocking(handle, size));
            }

            return ReadAllBlocking(handle, size);
        }

        private static byte[] ReadAllBlocking(IntPtr handle, int size)
        {
            byte[] buffer = new byte[size];
            int offset = 0;
            while (offset < size)
            {
                if (!WinApi.ReadFile(handle, buffer, offset, size - offset, out int read) || read <= 0)
                {
                    throw new IOException($"SqlProxy ReadFile failed err={Marshal.GetLastWin32Error()}");
                }
                offset += read;
            }
            return buffer;
        }

        /// <summary>
        /// Runs blocking pipe IO on a worker thread while the calling STA thread dispatches
        /// only cross-thread <c>SendMessage</c> (not posted UI work). Required so App Designer
        /// can finish nested sends while the SQL proxy waits for <c>WM_AR_SQLPROXY_PUMP</c>.
        /// </summary>
        private static void RunPipeIoWithSentMessageDispatch(Action action)
        {
            Exception? error = null;
            using var done = new ManualResetEvent(false);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    done.Set();
                }
            });

            WinApi.WaitForHandleDispatchingSentMessages(done);
            if (error != null)
            {
                throw error;
            }
        }

        private static T RunPipeIoWithSentMessageDispatch<T>(Func<T> func)
        {
            T? result = default;
            Exception? error = null;
            using var done = new ManualResetEvent(false);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    result = func();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
                finally
                {
                    done.Set();
                }
            });

            WinApi.WaitForHandleDispatchingSentMessages(done);
            if (error != null)
            {
                throw error;
            }

            return result!;
        }

        /// <summary>
        /// Thin wrapper so we always CloseHandle pipe ends we own.
        /// </summary>
        private sealed class SafePipeHandle : IDisposable
        {
            private IntPtr handle;
            private readonly bool ownsHandle;

            public SafePipeHandle(IntPtr handle, bool ownsHandle)
            {
                this.handle = handle;
                this.ownsHandle = ownsHandle;
            }

            public bool IsInvalid => handle == IntPtr.Zero;

            public IntPtr DangerousGetHandle() => handle;

            public void Dispose()
            {
                if (ownsHandle && handle != IntPtr.Zero)
                {
                    WinApi.CloseHandle(handle);
                    handle = IntPtr.Zero;
                }
            }
        }
    }
}
