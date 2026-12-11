using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Enumeration;
using System.IO.Hashing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jc.MediaImporter.Helpers;

public readonly record struct FileEntry(string Path, long Size, long LastWriteUtcTicks);

public class Files
{
    private const int HashBufferSize = 256 * 1024;
    private const int PartialChunkSize = 64 * 1024;

    internal static int DefaultIoConcurrency => Math.Clamp(Environment.ProcessorCount / 2, 2, 6);

    internal static string GetChecksum(string file)
    {
        var hasher = new XxHash128();
        var buffer = ArrayPool<byte>.Shared.Rent(HashBufferSize);
        try
        {
            using var stream = new FileStream(
                file,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: HashBufferSize,
                FileOptions.SequentialScan);

            int bytesRead;
            while ((bytesRead = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                hasher.Append(buffer.AsSpan(0, bytesRead));
            }

            Span<byte> hash = stackalloc byte[16];
            hasher.GetHashAndReset(hash);
            return Convert.ToHexString(hash);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static string GetPartialChecksum(string file, long fileSize)
    {
        if (fileSize <= PartialChunkSize * 3L)
        {
            return GetChecksum(file);
        }

        var hasher = new XxHash128();
        Span<byte> sizeBytes = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(sizeBytes, fileSize);
        hasher.Append(sizeBytes);

        var buffer = ArrayPool<byte>.Shared.Rent(PartialChunkSize);
        try
        {
            using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var chunk = buffer.AsSpan(0, PartialChunkSize);

            ReadAndAppend(handle, 0, chunk, hasher);
            ReadAndAppend(handle, (fileSize / 2) - (PartialChunkSize / 2), chunk, hasher);
            ReadAndAppend(handle, fileSize - PartialChunkSize, chunk, hasher);

            Span<byte> hash = stackalloc byte[16];
            hasher.GetHashAndReset(hash);
            return Convert.ToHexString(hash);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ReadAndAppend(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long offset, Span<byte> buffer, XxHash128 hasher)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = RandomAccess.Read(handle, buffer.Slice(totalRead), offset + totalRead);
            if (read == 0)
            {
                break;
            }
            totalRead += read;
        }

        if (totalRead > 0)
        {
            hasher.Append(buffer.Slice(0, totalRead));
        }
    }

    internal static IEnumerable<FileEntry> EnumerateFileEntries(string root)
    {
        if (!Directory.Exists(root))
        {
            throw new ArgumentException("The given root directory doesn't exist.", nameof(root));
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        return new FileSystemEnumerable<FileEntry>(
            root,
            (ref FileSystemEntry entry) => new FileEntry(
                entry.ToFullPath(),
                entry.Length,
                entry.LastWriteTimeUtc.UtcTicks),
            options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry entry) => !entry.IsDirectory
        };
    }

    internal static Task ProcessParallelAsync<T>(
        IEnumerable<T> source,
        Func<T, CancellationToken, ValueTask> body,
        int? maxDegreeOfParallelism = null,
        CancellationToken cancellationToken = default)
    {
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegreeOfParallelism ?? DefaultIoConcurrency,
            CancellationToken = cancellationToken
        };

        return Parallel.ForEachAsync(source, options, body);
    }

    public static IEnumerable<string> EnumerateFiles(string path, string searchPattern, SearchOption searchOpt)
    {
        try
        {
            var dirFiles = Enumerable.Empty<string>();
            if (searchOpt == SearchOption.AllDirectories)
            {
                dirFiles = Directory.EnumerateDirectories(path)
                    .SelectMany(x => EnumerateFiles(x, searchPattern, searchOpt));
            }

            return dirFiles.Concat(Directory.EnumerateFiles(path, searchPattern));
        }
        catch (UnauthorizedAccessException ex)
        {
            return Enumerable.Empty<string>();
        }
    }

    internal static void TraverseTreeParallelForEach(string root, Action<string> fileAction)
    {
        //Count of files traversed and timer for diagnostic output
        int fileCount = 0;
        var sw = Stopwatch.StartNew();

        // Determine whether to parallelize file processing on each folder based on processor count.
        int procCount = Environment.ProcessorCount;

        // Data structure to hold names of subfolders to be examined for files.
        Stack<string> dirs = new Stack<string>();

        if (!Directory.Exists(root))
        {
            throw new ArgumentException(
                "The given root directory doesn't exist.", nameof(root));
        }

        dirs.Push(root);

        while (dirs.Count > 0)
        {
            string currentDir = dirs.Pop();
            string[] subDirs = { };
            string[] files = { };

            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            // Thrown if we do not have discovery permission on the directory.
            catch (UnauthorizedAccessException e)
            {
                Console.WriteLine(e.Message);
                continue;
            }
            // Thrown if another process has deleted the directory after we retrieved its name.
            catch (DirectoryNotFoundException e)
            {
                Console.WriteLine(e.Message);
                continue;
            }

            // Push the subdirectories onto the stack for traversal.
            // This could also be done before handing the files.
            foreach (string str in subDirs)
                dirs.Push(str);

            try
            {
                files = Directory.GetFiles(currentDir);
            }
            catch (UnauthorizedAccessException e)
            {
                Console.WriteLine(e.Message);
                continue;
            }
            catch (DirectoryNotFoundException e)
            {
                Console.WriteLine(e.Message);
                continue;
            }
            catch (IOException e)
            {
                Console.WriteLine(e.Message);
                continue;
            }

            // Execute in parallel if there are enough files in the directory.
            // Otherwise, execute sequentially.Files are opened and processed
            // synchronously but this could be modified to perform async I/O.
            try
            {
                if (files.Length < procCount)
                {
                    foreach (var file in files)
                    {
                        fileAction(file);
                        fileCount++;
                    }
                }
                else
                {
                    Parallel.ForEach(files, () => 0,
                        (file, loopState, localCount) =>
                        {
                            fileAction(file);
                            return (int)++localCount;
                        },
                        (c) => { Interlocked.Add(ref fileCount, c); });
                }
            }
            catch (AggregateException ae)
            {
                ae.Handle((ex) =>
                {
                    if (ex is UnauthorizedAccessException)
                    {
                        // Here we just output a message and go on.
                        Console.WriteLine(ex.Message);
                        return true;
                    }
                    // Handle other exceptions here if necessary...

                    return false;
                });
            }
        }

        // For diagnostic purposes.
        Console.WriteLine("Processed {0} files in {1} milliseconds", fileCount, sw.ElapsedMilliseconds);
    }

    internal static void TraverseTreeParallelForEach(ICollection<string> paths, Action<string> fileAction)
    {
        //Count of files traversed and timer for diagnostic output
        int fileCount = 0;
        var sw = Stopwatch.StartNew();

        // Determine whether to parallelize file processing on each folder based on processor count.
        int procCount = Environment.ProcessorCount;

        // Execute in parallel if there are enough files in the directory.
        // Otherwise, execute sequentially.Files are opened and processed
        // synchronously but this could be modified to perform async I/O.
        try
        {
            if (paths.Count < procCount)
            {
                foreach (var file in paths)
                {
                    fileAction(file);
                    fileCount++;
                }
            }
            else
            {
                Parallel.ForEach(paths, () => 0,
                    (file, loopState, localCount) =>
                    {
                        fileAction(file);
                        return (int)++localCount;
                    },
                    (c) => { Interlocked.Add(ref fileCount, c); });
            }
        }
        catch (AggregateException ae)
        {
            ae.Handle((ex) =>
            {
                if (ex is UnauthorizedAccessException)
                {
                    // Here we just output a message and go on.
                    Console.WriteLine(ex.Message);
                    return true;
                }
                // Handle other exceptions here if necessary...

                return false;
            });
        }

        // For diagnostic purposes.
        Console.WriteLine("Processed {0} files in {1} milliseconds", fileCount, sw.ElapsedMilliseconds);
    }

    internal static void TraverseTreeParallelForEach(string root,
        Func<string, (bool SkipFiles, int FileCount)> folderAction, Action<string> fileAction, ref int fileCount,
        ref int dirCount)
    {
        //Count of files traversed and timer for diagnostic output
        var sw = Stopwatch.StartNew();

        // Determine whether to parallelize file processing on each folder based on processor count.
        int procCount = Environment.ProcessorCount;

        // Data structure to hold names of subfolders to be examined for files.
        Stack<string> dirs = new Stack<string>();

        if (!Directory.Exists(root))
        {
            throw new ArgumentException(
                "The given root directory doesn't exist.", nameof(root));
        }

        dirs.Push(root);
        dirCount++;

        while (dirs.Count > 0)
        {
            string currentDir = dirs.Pop();
            string[] subDirs = { };
            string[] files = { };

            bool skipFiles = false;

            try
            {
                (skipFiles, var c) = folderAction(currentDir);
                if (skipFiles)
                {
                    fileCount += c;
                }

                subDirs = Directory.GetDirectories(currentDir);
            }
            // Thrown if we do not have discovery permission on the directory.
            catch (UnauthorizedAccessException e)
            {
                Console.WriteLine(e.Message);
                continue;
            }
            // Thrown if another process has deleted the directory after we retrieved its name.
            catch (DirectoryNotFoundException e)
            {
                Console.WriteLine(e.Message);
                continue;
            }

            // Push the subdirectories onto the stack for traversal.
            // This could also be done before handing the files.
            foreach (string str in subDirs)
            {
                dirs.Push(str);
                dirCount++;
            }

            if (!skipFiles)
            {
                try
                {
                    files = Directory.GetFiles(currentDir);
                }
                catch (UnauthorizedAccessException e)
                {
                    Console.WriteLine(e.Message);
                    continue;
                }
                catch (DirectoryNotFoundException e)
                {
                    Console.WriteLine(e.Message);
                    continue;
                }
                catch (IOException e)
                {
                    Console.WriteLine(e.Message);
                    continue;
                }

                // Execute in parallel if there are enough files in the directory.
                // Otherwise, execute sequentially.Files are opened and processed
                // synchronously but this could be modified to perform async I/O.
                try
                {
                    if (files.Length < procCount)
                    {
                        foreach (var file in files)
                        {
                            fileAction(file);
                            fileCount++;
                        }
                    }
                    else
                    {
                        int localFileCount = 0;
                        Parallel.ForEach(files, () => 0,
                            (file, loopState, localCount) =>
                            {
                                fileAction(file);
                                return (int)++localCount;
                            },
                            (c) => { Interlocked.Add(ref localFileCount, c); });
                        fileCount += localFileCount;
                    }
                }
                catch (AggregateException ae)
                {
                    ae.Handle((ex) =>
                    {
                        if (ex is UnauthorizedAccessException)
                        {
                            // Here we just output a message and go on.
                            Console.WriteLine(ex.Message);
                            return true;
                        }
                        // Handle other exceptions here if necessary...

                        return false;
                    });
                }
            }
        }

        // For diagnostic purposes.
        Console.WriteLine("Processed {0} files in {1} milliseconds", fileCount, sw.ElapsedMilliseconds);
    }
}