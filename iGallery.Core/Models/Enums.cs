namespace iGallery.Core.Models;

public enum MediaType
{
    Image = 0,
    Video = 1
}

public enum MediaLocationState
{
    LocalOnly = 0,
    RemoteOnly = 1,
    BothLocalAndRemote = 2
}

public enum MediaSourceFilter
{
    LocalAndRemote = 0,
    LocalOnly = 1,
    RemoteOnly = 2
}

public enum FolderViewMode
{
    LargeGrid = 0,
    List = 1
}

public enum SortOrder
{
    DateDescending = 0,
    DateAscending = 1,
    NameAscending = 2,
    NameDescending = 3,
    SizeDescending = 4
}

public enum FolderFilterMode
{
    ExcludeSelected = 0,
    IncludeOnlySelected = 1
}

public enum ServerProtocol
{
    Sftp = 0,
    Ftp = 1,
    FtpsExplicit = 2,
    FtpsImplicit = 3
}

public enum UploadBehavior
{
    KeepLocal = 0,
    DeleteLocalAfterUpload = 1
}
