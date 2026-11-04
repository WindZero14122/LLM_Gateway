using System.Diagnostics;
using Windows.Storage;
using Windows.System;

namespace LLMGateway.App;

/// <summary>
/// Opens files, folders and the file location through Windows shell semantics.
/// The service never builds command lines and only launches entries the access
/// policy classifies as safe to open.
/// </summary>
public sealed class ProjectFileShellService
{
    public async Task<string?> OpenFileAsync(string fullPath, string name)
    {
        if (!ProjectFileAccessPolicy.CanOpenExternally(name))
            return "该文件类型不在允许直接打开的范围，可复制路径或在资源管理器中定位。";
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(fullPath);
            var launched = await Launcher.LaunchFileAsync(file);
            return launched ? null : "系统未找到可打开该文件的默认应用。";
        }
        catch (FileNotFoundException)
        {
            return "文件不存在，可能已被移动或删除。";
        }
        catch (Exception exception)
        {
            return "打开文件失败：" + exception.Message;
        }
    }

    public async Task<string?> OpenFolderAsync(string fullPath)
    {
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(fullPath);
            var launched = await Launcher.LaunchFolderAsync(folder);
            return launched ? null : "系统未能打开该目录。";
        }
        catch (DirectoryNotFoundException)
        {
            return "目录不存在或不可访问。";
        }
        catch (Exception exception)
        {
            return "打开目录失败：" + exception.Message;
        }
    }

    public async Task<string?> RevealFileAsync(string fullPath)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(fullPath);
            var options = new FolderLauncherOptions();
            options.ItemsToSelect.Add(file);
            var parent = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(fullPath));
            var launched = await Launcher.LaunchFolderAsync(parent, options);
            return launched ? null : "系统未能定位该文件。";
        }
        catch (FileNotFoundException)
        {
            return "文件不存在，可能已被移动或删除。";
        }
        catch (DirectoryNotFoundException)
        {
            return "目录不存在或不可访问。";
        }
        catch (Exception exception)
        {
            return "定位文件失败：" + exception.Message;
        }
    }

    public Task<string?> RunExecutableAsync(string fullPath, string name)
    {
        if (!ProjectFileAccessPolicy.IsExecutableFile(name))
            return Task.FromResult<string?>("该文件类型不是可直接运行的程序。");

        if (!File.Exists(fullPath))
            return Task.FromResult<string?>("文件不存在，可能已被移动或删除。");

        try
        {
            var workingDirectory = Path.GetDirectoryName(fullPath);
            var startInfo = new ProcessStartInfo
            {
                FileName = fullPath,
                WorkingDirectory = string.IsNullOrEmpty(workingDirectory) ? string.Empty : workingDirectory,
                UseShellExecute = true
            };
            using var process = Process.Start(startInfo);
            return Task.FromResult<string?>(null);
        }
        catch (System.ComponentModel.Win32Exception win32Exception) when (win32Exception.NativeErrorCode == 1223)
        {
            return Task.FromResult<string?>("已取消运行。");
        }
        catch (Exception exception)
        {
            return Task.FromResult<string?>("运行程序失败：" + exception.Message);
        }
    }
}
