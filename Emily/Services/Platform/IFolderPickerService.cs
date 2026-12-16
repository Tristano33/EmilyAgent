using System.Threading.Tasks;

namespace Emily.Services.Platform;

public interface IFolderPickerService
{
    Task<string?> PickFolderAsync(string title);
}
