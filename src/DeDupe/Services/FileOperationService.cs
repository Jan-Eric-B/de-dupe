using DeDupe.Enums;
using DeDupe.Models.Results;
using Microsoft.Extensions.Logging;
using Microsoft.VisualBasic.FileIO;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;
using System.Threading.Tasks;

namespace DeDupe.Services
{
    /// <inheritdoc/>
    public sealed partial class FileOperationService(ILogger<FileOperationService> logger) : IFileOperationService
    {
        private readonly ILogger<FileOperationService> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        /// <inheritdoc />
        public async Task<FileOperationResult> ExecuteAsync(IReadOnlyList<string> filePaths, string destinationFolder, FileOperationType operationType)
        {
            if (filePaths.Count == 0 || string.IsNullOrEmpty(destinationFolder))
            {
                return FileOperationResult.Empty;
            }

            LogFileOperationStarting(operationType, filePaths.Count);

            try
            {
                FileOperationResult result = await Task.Run(() =>
                {
                    EnsureDirectoryExists(destinationFolder);

                    int successCount = 0;
                    int failCount = 0;
                    List<string> successfulPaths = [];
                    List<string> failedPaths = [];

                    foreach (string sourcePath in filePaths)
                    {
                        (bool success, string? error) = ProcessSingleFile(sourcePath, destinationFolder, operationType);

                        if (success)
                        {
                            successCount++;
                            successfulPaths.Add(sourcePath);
                        }
                        else
                        {
                            failCount++;
                            failedPaths.Add(sourcePath);
                            LogFileOperationSkipped(operationType, sourcePath, error);
                        }
                    }

                    return new FileOperationResult(successCount, failCount, successfulPaths, failedPaths);
                });

                LogFileOperationCompleted(operationType, result.SuccessCount, result.FailedCount);
                return result;
            }
            catch (Exception ex)
            {
                LogFileOperationAborted(ex, operationType);
                return new FileOperationResult(0, filePaths.Count, [], [.. filePaths]);
            }
        }

        /// <inheritdoc />
        public async Task<FileOperationResult> ExecuteGroupedAsync(IReadOnlyDictionary<string, List<string>> filesByGroupName, string rootFolder, FileOperationType operationType)
        {
            if (filesByGroupName.Count == 0 || string.IsNullOrEmpty(rootFolder))
            {
                return FileOperationResult.Empty;
            }

            int totalFiles = filesByGroupName.Values.Sum(v => v.Count);
            LogFileOperationStarting(operationType, totalFiles);

            try
            {
                FileOperationResult result = await Task.Run(() =>
                {
                    int totalSuccess = 0;
                    int totalFailed = 0;
                    List<string> successfulPaths = [];
                    List<string> failedPaths = [];

                    foreach (KeyValuePair<string, List<string>> groupEntry in filesByGroupName)
                    {
                        string? groupName = FolderNameValidationService.Sanitize(groupEntry.Key);

                        if (string.IsNullOrEmpty(groupName))
                        {
                            LogInvalidGroupName(groupEntry.Key);
                            totalFailed += groupEntry.Value.Count;
                            failedPaths.AddRange(groupEntry.Value);
                            continue;
                        }

                        string groupFolder = Path.Combine(rootFolder, groupName);

                        try
                        {
                            EnsureDirectoryExists(groupFolder);
                        }
                        catch (Exception ex)
                        {
                            LogGroupFolderCreationFailed(ex, groupFolder);
                            totalFailed += groupEntry.Value.Count;
                            failedPaths.AddRange(groupEntry.Value);
                            continue;
                        }

                        foreach (string sourcePath in groupEntry.Value)
                        {
                            (bool success, string? error) = ProcessSingleFile(sourcePath, groupFolder, operationType);

                            if (success)
                            {
                                totalSuccess++;
                                successfulPaths.Add(sourcePath);
                            }
                            else
                            {
                                totalFailed++;
                                failedPaths.Add(sourcePath);
                                LogFileOperationSkipped(operationType, sourcePath, error);
                            }
                        }
                    }

                    return new FileOperationResult(totalSuccess, totalFailed, successfulPaths, failedPaths);
                });

                LogFileOperationCompleted(operationType, result.SuccessCount, result.FailedCount);
                return result;
            }
            catch (Exception ex)
            {
                LogFileOperationAborted(ex, operationType);
                return new FileOperationResult(0, totalFiles, [], [.. filesByGroupName.Values.SelectMany(v => v)]);
            }
        }

        private static (bool Success, string? Error) ProcessSingleFile(string sourcePath, string destinationFolder, FileOperationType operationType)
        {
            try
            {
                if (!File.Exists(sourcePath))
                {
                    return (false, "Source file not found");
                }

                string fileName = Path.GetFileName(sourcePath);
                string destinationPath = GetUniqueFilePath(Path.Combine(destinationFolder, fileName));

                if (operationType == FileOperationType.Move)
                {
                    File.Move(sourcePath, destinationPath);
                }
                else
                {
                    File.Copy(sourcePath, destinationPath, overwrite: false);
                }

                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        private static string GetUniqueFilePath(string filePath)
        {
            if (!File.Exists(filePath))
            {
                return filePath;
            }

            string directory = Path.GetDirectoryName(filePath) ?? string.Empty;
            string fileNameWithoutExt = Path.GetFileNameWithoutExtension(filePath);
            string extension = Path.GetExtension(filePath);

            int counter = 1;
            string newPath;
            do
            {
                newPath = Path.Combine(directory, $"{fileNameWithoutExt} ({counter}){extension}");
                counter++;
            } while (File.Exists(newPath));

            return newPath;
        }

        private static void EnsureDirectoryExists(string path)
        {
            if (!Directory.Exists(path))
            {
                Directory.CreateDirectory(path);
            }
        }

        /// <inheritdoc />
        public async Task<FileOperationResult> DeleteAsync(IReadOnlyList<string> filePaths, bool permanentDelete)
        {
            if (filePaths.Count == 0)
            {
                return FileOperationResult.Empty;
            }

            LogDeletionStarting(permanentDelete, filePaths.Count);

            try
            {
                FileOperationResult result = permanentDelete
                    ? await Task.Run(() => DeletePermanently(filePaths))
                    : await Task.Run(() => DeleteToRecycleBinAsync(filePaths));

                LogDeletionCompleted(permanentDelete, result.SuccessCount, result.FailedCount);
                return result;
            }
            catch (Exception ex)
            {
                LogDeletionAborted(ex);
                return new FileOperationResult(0, filePaths.Count, [], [.. filePaths]);
            }
        }

        private FileOperationResult DeletePermanently(IReadOnlyList<string> filePaths)
        {
            List<string> deleted = [];
            List<string> failed = [];

            foreach (string filePath in filePaths)
            {
                try
                {
                    if (!File.Exists(filePath))
                    {
                        LogFileNotFoundForDeletion(filePath);
                        failed.Add(filePath);
                        continue;
                    }

                    File.Delete(filePath);
                    deleted.Add(filePath);
                }
                catch (Exception ex)
                {
                    LogFileDeletionFailed(ex, filePath);
                    failed.Add(filePath);
                }
            }

            return new FileOperationResult(deleted.Count, failed.Count, deleted, failed);
        }

        private async Task<FileOperationResult> DeleteToRecycleBinAsync(IReadOnlyList<string> filePaths)
        {
            List<string> deleted = [];
            List<string> failed = [];
            List<string> existing = [];

            foreach (string filePath in filePaths)
            {
                if (File.Exists(filePath))
                {
                    existing.Add(filePath);
                }
                else
                {
                    LogFileNotFoundForDeletion(filePath);
                    failed.Add(filePath);
                }
            }

            if (existing.Count > 0)
            {
                // Recycle everything in a single shell transaction.
                try
                {
                    await RunOnStaThreadAsync(() => RecycleBatch(existing));
                }
                catch (Exception ex)
                {
                    LogBatchRecycleFailed(ex, existing.Count);
                }

                foreach (string filePath in existing)
                {
                    if (!File.Exists(filePath))
                    {
                        deleted.Add(filePath);
                        continue;
                    }

                    try
                    {
                        FileSystem.DeleteFile(filePath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                        deleted.Add(filePath);
                    }
                    catch (Exception ex)
                    {
                        LogFileDeletionFailed(ex, filePath);
                        failed.Add(filePath);
                    }
                }
            }

            return new FileOperationResult(deleted.Count, failed.Count, deleted, failed);
        }

        #region Recycle Bin COM Interop

        private const uint CLSCTX_INPROC_SERVER = 1;

        private const uint FOF_SILENT = 0x0004;
        private const uint FOF_NOCONFIRMATION = 0x0010;
        private const uint FOF_ALLOWUNDO = 0x0040;
        private const uint FOF_NOERRORUI = 0x0400;
        private const uint FOFX_RECYCLEONDELETE = 0x00080000;

        private static readonly StrategyBasedComWrappers _comWrappers = new();
        private static readonly Guid CLSID_FileOperation = new("3ad05575-8857-4850-9277-11b85bdb8e09");

        /// <summary>
        /// Deletes all files to recycle bin in one <c>IFileOperation</c> transaction.
        /// </summary>
        private static void RecycleBatch(IReadOnlyList<string> filePaths)
        {
            Guid clsid = CLSID_FileOperation;
            Guid iid = typeof(IFileOperation).GUID;

            int hr = CoCreateInstance(in clsid, 0, CLSCTX_INPROC_SERVER, in iid, out nint operationPtr);
            ThrowIfFailed(hr);

            IFileOperation operation = (IFileOperation)_comWrappers.GetOrCreateObjectForComInstance(operationPtr, CreateObjectFlags.None);
            Marshal.Release(operationPtr);

            ThrowIfFailed(operation.SetOperationFlags(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOFX_RECYCLEONDELETE));

            Guid shellItemIid = typeof(IShellItem).GUID;

            foreach (string filePath in filePaths)
            {
                // Files that cannot be resolved are skipped-
                hr = SHCreateItemFromParsingName(filePath, 0, in shellItemIid, out nint itemPtr);
                if (hr < 0 || itemPtr == 0)
                {
                    continue;
                }

                IShellItem shellItem = (IShellItem)_comWrappers.GetOrCreateObjectForComInstance(itemPtr, CreateObjectFlags.None);
                Marshal.Release(itemPtr);

                operation.DeleteItem(shellItem, 0);
            }

            ThrowIfFailed(operation.PerformOperations());
        }

        private static Task RunOnStaThreadAsync(Action action)
        {
            TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            Thread thread = new(() =>
            {
                try
                {
                    action();
                    tcs.SetResult();
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            })
            {
                IsBackground = true
            };

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            return tcs.Task;
        }

        private static void ThrowIfFailed(int hr)
        {
            if (hr < 0)
            {
                Marshal.ThrowExceptionForHR(hr);
            }
        }

        [LibraryImport("ole32.dll")]
        private static partial int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

        [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial int SHCreateItemFromParsingName(string pszPath, nint pbc, in Guid riid, out nint ppv);

        #endregion Recycle Bin COM Interop

        #region Logging

        [LoggerMessage(Level = LogLevel.Information, Message = "{Operation} starting for {FileCount} files")]
        private partial void LogFileOperationStarting(FileOperationType operation, int fileCount);

        [LoggerMessage(Level = LogLevel.Information, Message = "{Operation} completed: {SuccessCount} succeeded, {FailedCount} failed")]
        private partial void LogFileOperationCompleted(FileOperationType operation, int successCount, int failedCount);

        [LoggerMessage(Level = LogLevel.Error, Message = "{Operation} operation aborted")]
        private partial void LogFileOperationAborted(Exception ex, FileOperationType operation);

        [LoggerMessage(Level = LogLevel.Warning, Message = "File {Operation} skipped for {FilePath}: {Reason}")]
        private partial void LogFileOperationSkipped(FileOperationType operation, string filePath, string? reason);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Group name '{OriginalName}' produced invalid folder name, group skipped")]
        private partial void LogInvalidGroupName(string originalName);

        [LoggerMessage(Level = LogLevel.Error, Message = "Group folder creation failed for {FolderPath}")]
        private partial void LogGroupFolderCreationFailed(Exception ex, string folderPath);

        [LoggerMessage(Level = LogLevel.Information, Message = "Deletion starting (Permanent: {Permanent}) for {FileCount} files")]
        private partial void LogDeletionStarting(bool permanent, int fileCount);

        [LoggerMessage(Level = LogLevel.Information, Message = "Deletion completed (Permanent: {Permanent}): {SuccessCount} succeeded, {FailedCount} failed")]
        private partial void LogDeletionCompleted(bool permanent, int successCount, int failedCount);

        [LoggerMessage(Level = LogLevel.Error, Message = "Deletion operation aborted")]
        private partial void LogDeletionAborted(Exception ex);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Batched recycle-bin delete failed for {FileCount} files, falling back to per-file deletion")]
        private partial void LogBatchRecycleFailed(Exception ex, int fileCount);

        [LoggerMessage(Level = LogLevel.Warning, Message = "File not found for deletion: {FilePath}")]
        private partial void LogFileNotFoundForDeletion(string filePath);

        [LoggerMessage(Level = LogLevel.Error, Message = "File deletion failed for {FilePath}")]
        private partial void LogFileDeletionFailed(Exception ex, string filePath);

        #endregion Logging
    }

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    internal partial interface IShellItem
    {
        [PreserveSig] int BindToHandler(nint pbc, in Guid bhid, in Guid riid, out nint ppv);
        [PreserveSig] int GetParent(out nint ppsi);
        [PreserveSig] int GetDisplayName(int sigdnName, out nint ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(nint psi, uint hint, out int piOrder);
    }

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    internal partial interface IFileOperation
    {
        [PreserveSig] int Advise(nint pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage(string pszMessage);
        [PreserveSig] int SetProgressDialog(nint popd);
        [PreserveSig] int SetProperties(nint pproparray);
        [PreserveSig] int SetOwnerWindow(nint hwndOwner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem psiItem);
        [PreserveSig] int ApplyPropertiesToItems(nint punkItems);
        [PreserveSig] int RenameItem(IShellItem psiItem, string pszNewName, nint pfopsItem);
        [PreserveSig] int RenameItems(nint pUnkItems, string pszNewName);
        [PreserveSig] int MoveItem(IShellItem psiItem, IShellItem psiDestinationFolder, string? pszNewName, nint pfopsItem);
        [PreserveSig] int MoveItems(nint punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int CopyItem(IShellItem psiItem, IShellItem psiDestinationFolder, string? pszCopyName, nint pfopsItem);
        [PreserveSig] int CopyItems(nint punkItems, IShellItem psiDestinationFolder);
        [PreserveSig] int DeleteItem(IShellItem psiItem, nint pfopsItem);
        [PreserveSig] int DeleteItems(nint punkItems);
        [PreserveSig] int NewItem(IShellItem psiDestinationFolder, uint dwFileAttributes, string pszName, string? pszTemplateName, nint pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }
}