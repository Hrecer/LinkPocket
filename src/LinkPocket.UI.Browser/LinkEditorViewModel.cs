using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using LinkPocket.Contracts;
using LinkPocket.Services;
using LinkPocket.I18n;

namespace LinkPocket.ViewModels;

/// <summary>
/// 链接编辑器视图模型（新建 / 编辑共用，整页覆盖层形态，与链接详情页对齐）。
/// 新建：固定在浏览模块当前目录创建（不再选择所属目录）；
/// 编辑：仅更新 URL/标题/描述，不移动所属目录（LinkUpdateAsync 不传 listId 即保持原目录）。
/// </summary>
public class LinkEditorViewModel : INotifyPropertyChanged
{
    private readonly BrowserViewModel _host;

    /// <summary>
    /// 正在进行的抓取。关闭编辑器 / 再次抓取时取消——抓取可能弹一个人机验证窗口，
    /// 不取消的话用户关掉编辑器之后那个窗口会一直挂在桌面上（实测踩过）。
    /// </summary>
    private CancellationTokenSource? _fetchCts;

    /// <summary>中止正在进行的抓取（编辑器关闭、应用退出时调用；可重复调用）。</summary>
    public void CancelFetching() => Interlocked.Exchange(ref _fetchCts, null)?.Cancel();
    private readonly string? _editLinkId;
    private readonly string? _createListId;
    private readonly EngineClient _client;

    private LinkEditorViewModel(EngineClient client, BrowserViewModel host, string? editLinkId, string? createListId)
    {
        _client = client;
        _host = host;
        _editLinkId = editLinkId;
        _createListId = createListId;
        // 保存可用性只由「正在加载 / 正在抓取」决定：校验在点保存时做（SaveAsync 里逐条判），
        // 不拿"有没有错误行"当开关——那样任何一次失败（抓不到描述、保存本身失败）都会把按钮
        // 永久灰住，用户改对了也点不了。
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => !IsLoading && !IsFetching);
        CancelCommand = new RelayCommand(() => _host.CloseEditorPage());
        // 一键解析（补缺）+ 三枚单字段抓取（只覆盖该字段）：共用同一次网络抓取，差别只在"写哪几个字段"
        FetchMetadataCommand = new RelayCommand(() => _ = FetchFieldAsync(FetchField.All), CanFetch);
        FetchTitleCommand = new RelayCommand(() => _ = FetchFieldAsync(FetchField.Title), CanFetch);
        FetchIconCommand = new RelayCommand(() => _ = FetchFieldAsync(FetchField.Icon), CanFetch);
        FetchDescriptionCommand = new RelayCommand(() => _ = FetchFieldAsync(FetchField.Description), CanFetch);
        ClearFaviconCommand = new RelayCommand(ClearFavicon, () => CanClearFavicon);   // 与属性口径一致（含 IsFetching）
        if (IsEditMode) _ = LoadForEditAsync();
    }

    /// <summary>抓取类命令的共用可用性：加载/解析中禁用，URL 非空才发请求。</summary>
    private bool CanFetch() => !IsLoading && !IsFetching && !string.IsNullOrWhiteSpace(Url);

    /// <summary>新建模式：在浏览模块当前目录创建（null = 根级）。</summary>
    public LinkEditorViewModel(EngineClient client, BrowserViewModel host, string? initialListId)
        : this(client, host, null, initialListId) { }

    /// <summary>编辑模式工厂：预填链接数据。</summary>
    public static LinkEditorViewModel ForEdit(EngineClient client, BrowserViewModel host, string linkId)
        => new(client, host, linkId, null);

    public bool IsEditMode => _editLinkId != null;

    /// <summary>正在编辑的链接 ID（新建模式 = null，尚无实体）。跨页删除的"编辑优先"闸用。</summary>
    public string? EditingLinkId => _editLinkId;
    public LocValue TitleText => IsEditMode ? Loc.K("editor.title.edit") : Loc.K("editor.title.create");
    public string TitleIcon => IsEditMode ? "pencil-outline" : "link-plus";

    /// <summary>上一次「一键解析」自动写进标题/描述的值（null = 对应字段里没有自动值）。
    /// 它回答「这一格归谁」：用户自己敲的内容永不作废；URL 换了目标时，没被用户改过的自动值
    /// 必须作废——否则下一次「一键解析」会把它当成用户输入而跳过，界面停在第一个站点的结果
    /// （实测：A 成功 → B 失败 → C 成功，标题与描述仍是 A 的）。</summary>
    private string? _autoFilledTitle;
    private string? _autoFilledDescription;

    /// <summary>编辑模式从旧链接预填、且用户还没改过的标题/描述（null = 没有预填值）。
    /// 它们属于旧 URL：用户把地址改成另一个目标后，若仍原样保留就必须作废——
    /// 否则「一键解析只补缺」会把旧站点的标题当成用户输入，永远不更新。</summary>
    private string? _loadedTitle;
    private string? _loadedDescription;

    private string _url = string.Empty;
    public string Url
    {
        get => _url;
        set
        {
            if (_url != value)
            {
                var prevEmpty = string.IsNullOrWhiteSpace(_url);
                var nextEmpty = string.IsNullOrWhiteSpace(value);
                var targetChanged = !string.Equals(_url.Trim(), value.Trim(), StringComparison.Ordinal);
                _url = value;
                OnPropertyChanged();
                ClearError();
                ClearNotice();
                // URL 换了目标站点：属于旧目标的标题/描述（解析填入的、编辑预填的，只要用户没改过）随之作废；
                // favicon 与「清除」标志、还在后台加载的旧预览同样作废（防张冠李戴写错图标）。
                if (targetChanged) DropMetadataForPreviousTarget();
                _pendingFaviconUrl = null;
                _clearFavicon = false;
                _faviconPreviewToken++;
                // CanExecute 只依赖「空/非空」布尔；无错误时 ClearError 不触发通知 →
                // 空↔非空翻转必须显式重评估命令（否则按钮可用态不刷新）
                if (prevEmpty != nextEmpty) CommandRefresh.Request();
            }
        }
    }

    private string _linkTitle = string.Empty;
    public string LinkTitle
    {
        get => _linkTitle;
        set
        {
            if (_linkTitle != value)
            {
                _linkTitle = value;
                _autoFilledTitle = null;   // 用户改过 = 这一格归用户，URL 变更时不再跟着站点作废
                _loadedTitle = null;
                OnPropertyChanged();
                ClearError();
                ClearNotice();
            }
        }
    }

    private string _description = string.Empty;
    public string Description
    {
        get => _description;
        set
        {
            if (_description != value)
            {
                _description = value;
                _autoFilledDescription = null;
                _loadedDescription = null;
                OnPropertyChanged();
                ClearError();
                ClearNotice();
            }
        }
    }

    /// <summary>URL 换了目标：清空属于旧目标、且用户没改过的标题/描述——
    /// 包括上一次解析自动填入的，以及编辑模式从旧链接预填的（新一次解析会重新补上）。
    /// 用户自己填的内容不受影响。</summary>
    private void DropMetadataForPreviousTarget()
    {
        if (_autoFilledTitle is not null || _loadedTitle is not null) LinkTitle = string.Empty;
        if (_autoFilledDescription is not null || _loadedDescription is not null) Description = string.Empty;
        _autoFilledTitle = null;
        _autoFilledDescription = null;
        _loadedTitle = null;
        _loadedDescription = null;
    }

    /// <summary>写入解析到的标题并记下归属（URL 变更时据此作废）；与当前值相同则不记——那本来就是用户的内容。</summary>
    private void SetFetchedTitle(string title)
    {
        if (string.Equals(LinkTitle, title, StringComparison.Ordinal)) return;
        LinkTitle = title;
        _autoFilledTitle = LinkTitle;
    }

    /// <summary>写入解析到的描述并记下归属（同 <see cref="SetFetchedTitle"/>）。</summary>
    private void SetFetchedDescription(string description)
    {
        if (string.Equals(Description, description, StringComparison.Ordinal)) return;
        Description = description;
        _autoFilledDescription = Description;
    }

    private bool _isLoading;
    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (_isLoading != value)
            {
                _isLoading = value;
                OnPropertyChanged();
                // CanClearFavicon 含 !IsLoading：预填时 favicon 在加载中置位（那一刻重评估为 false），
                // 加载收尾若不重评估，清除按钮的可见性会**永久停在 false**（实测：取消再进编辑后按钮消失）。
                OnPropertyChanged(nameof(CanClearFavicon));
                CommandRefresh.Request();
            }
        }
    }

    private LocValue? _error;

    /// <summary>**阻断性**错误行（校验不过 / 加载失败 / 保存失败）：它挡保存，因为这时候提交出去的东西是错的。</summary>
    public LocValue? Error
    {
        get => _error;
        set
        {
            if (Equals(_error, value)) return;
            _error = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
            OnPropertyChanged(nameof(Banner));
            OnPropertyChanged(nameof(HasBanner));
            CommandRefresh.Request();
        }
    }

    public bool HasError => Error is { IsEmpty: false };

    private LocValue? _notice;

    /// <summary>
    /// **非阻断**提示行（抓取没拿到标题 / 描述 / 图标，或站点要求安全验证）。
    /// 它说的是"这一项没弄到，你可以自己填"，不是"表单有问题"——所以**不参与保存可用性**：
    /// 页面本来就没写描述时，把它当成错误会让保存按钮永远灰着（用户既没写错也点不了）。
    /// </summary>
    public LocValue? Notice
    {
        get => _notice;
        set
        {
            if (Equals(_notice, value)) return;
            _notice = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasNotice));
            OnPropertyChanged(nameof(Banner));
            OnPropertyChanged(nameof(HasBanner));
        }
    }

    public bool HasNotice => Notice is { IsEmpty: false };

    /// <summary>横幅实际显示的那一行：阻断性错误优先（它更需要被看见），否则显示提示。</summary>
    public LocValue? Banner => HasError ? Error : Notice;
    public bool HasBanner => HasError || HasNotice;

    private void ClearError() { if (HasError) Error = null; }
    private void ClearNotice() { if (HasNotice) Notice = null; }

    public ICommand SaveCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand FetchMetadataCommand { get; }
    public ICommand FetchTitleCommand { get; }
    public ICommand FetchIconCommand { get; }
    public ICommand FetchDescriptionCommand { get; }
    public ICommand ClearFaviconCommand { get; }

    // —— 图标/元数据 ——
    /// <summary>自动解析得到的 favicon 地址（保存时随链接写入内核缓存）。</summary>
    private string? _pendingFaviconUrl;
    /// <summary>编辑模式标记「清除图标」：保存时写入空 favicon。</summary>
    private bool _clearFavicon;
    /// <summary>后台图标预览的代际：URL 变更 / 清除 / 新一次解析都会作废旧预览，避免晚到的图覆盖新状态。</summary>
    private int _faviconPreviewToken;

    private System.Windows.Media.Imaging.BitmapImage? _favicon;
    /// <summary>头部卡片展示的图标：编辑模式为已有 favicon，解析后为预览图，清除后回落默认图标。</summary>
    public System.Windows.Media.Imaging.BitmapImage? Favicon
    {
        get => _favicon;
        private set
        {
            if (_favicon != value)
            {
                _favicon = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(HasFavicon));
                OnPropertyChanged(nameof(CanClearFavicon));   // 图标有无驱动清除按钮可用性
                CommandRefresh.Request();
            }
        }
    }
    public bool HasFavicon => Favicon != null;

    private bool _isFetching;
    /// <summary>正在自动解析网站元数据（URL 卡片按钮转圈，保存按钮同步禁用）。</summary>
    public bool IsFetching
    {
        get => _isFetching;
        set { if (_isFetching != value) { _isFetching = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanClearFavicon)); CommandRefresh.Request(); } }
    }

    /// <summary>抓取中的字段（"all" / "title" / "icon" / "description"；null = 空闲）——四枚按钮的转圈态据此投影。</summary>
    private string? _fetchingField;

    /// <summary>正在整页一键解析（URL 卡片按钮转圈）。</summary>
    public bool IsFetchingAll => _fetchingField == "all";
    /// <summary>正在单独抓取标题（标题按钮转圈）。</summary>
    public bool IsFetchingTitle => _fetchingField == "title";
    /// <summary>正在单独抓取图标（图标徽标按钮转圈）。</summary>
    public bool IsFetchingIcon => _fetchingField == "icon";
    /// <summary>正在单独抓取描述（描述按钮转圈）。</summary>
    public bool IsFetchingDescription => _fetchingField == "description";

    private void SetFetchingField(string? field)
    {
        _fetchingField = field;
        OnPropertyChanged(nameof(IsFetchingAll));
        OnPropertyChanged(nameof(IsFetchingTitle));
        OnPropertyChanged(nameof(IsFetchingIcon));
        OnPropertyChanged(nameof(IsFetchingDescription));
    }

    /// <summary>是否可清除图标：仅编辑模式、当前确实有图标（原链接带图标或已解析出图标）且不在加载/解析中
    /// （无图标时按钮不应出现——"清除不存在的图标"是无意义操作；清除后图标置空，按钮随之隐藏）。</summary>
    public bool CanClearFavicon => IsEditMode && HasFavicon && !IsLoading && !IsFetching;

    /// <summary>抓取作用域：All = 整页一键解析（只补缺、不覆盖用户输入）；其余 = 单字段抓取（用结果**覆盖**该字段）。
    /// 「补缺」只认用户自己填的内容——上一次解析自动填入的值在 URL 变更时已经作废，不会被当成用户输入留下。</summary>
    private enum FetchField { All, Title, Icon, Description }

    /// <summary>抓取共用实现（一键补缺 / 单字段覆盖都走这一条）：
    /// 网络抓取与"URL 快照校验、取消即丢弃"同口径；差别只在写哪几个字段。
    /// 单字段的语义 = 用户的明确意图（"只更新这一个"）：抓到就**覆盖**（站点标题改了要刷新）；
    /// 没抓到 → 保持原值 + **非阻断提示行**说明（绝不因为"没抓到"把用户输入清掉，也不因此挡住保存）。</summary>
    private async Task FetchFieldAsync(FetchField field)
    {
        if (string.IsNullOrWhiteSpace(Url)) return;
        try
        {
            IsFetching = true;
            SetFetchingField(field switch
            {
                FetchField.Title => "title",
                FetchField.Icon => "icon",
                FetchField.Description => "description",
                _ => "all",
            });
            ClearNotice();   // 新一次抓取清掉上一次的提示行（阻断性错误不在此清：它归校验管）
            var url = Url.Trim();   // URL 快照——解析期间 URL 被用户修改则丢弃旧结果（防 A 的结果写进 B）
            // 这次抓取挂一个可取消的令牌：关闭编辑器 / 再点一次解析都要立刻中止旧请求。
            // 抓取可能弹一个人机验证窗口——不取消的话，用户关掉编辑器之后那个窗口还挂在桌面上。
            var cts = new CancellationTokenSource();
            Interlocked.Exchange(ref _fetchCts, cts)?.Cancel();

            var meta = await _client.LinkMetadataFetchAsync(url, interactive: true, ct: cts.Token);
            if (!_host.IsEditorPageOpen) return;   // 解析耗时期间用户已取消：丢弃结果，不写已废弃的 VM（并发覆盖）
            if (!string.Equals(url, Url.Trim(), StringComparison.Ordinal)) return;   // URL 已改 → 旧解析结果作废
            if (meta == null) { Notice = Loc.K("editor.resolveFailed"); return; }

            switch (field)
            {
                case FetchField.All:
                    if (!string.IsNullOrWhiteSpace(meta.Title) && string.IsNullOrWhiteSpace(LinkTitle))
                        SetFetchedTitle(meta.Title.Trim());
                    if (!string.IsNullOrWhiteSpace(meta.Description) && string.IsNullOrWhiteSpace(Description))
                        SetFetchedDescription(meta.Description.Trim());
                    // 图标只影响预览，不进「解析完成」的判据：地址先记下（保存照常写入），预览后台加载——
                    // 不让一张 16 KB 图标的下载把标题/描述的落地拖住（慢站点的图标下载常常比整页元数据还久）。
                    if (!string.IsNullOrWhiteSpace(meta.FaviconUrl))
                        ApplyFaviconInBackground(meta.FaviconUrl);

                    // 一键解析只补缺、不覆盖用户输入，但**补完仍空着的就不能装作成功**：
                    // 只有图标解析出来、标题描述空着且不吭声，用户会读成"解析坏了"。
                    // 判据 = 补完后的实际状态（用户自己填过的字段不算失败）；只有描述为空不报——
                    // 页面没写 description 是常态，不该每次都弹一条错误。
                    var noTitle = string.IsNullOrWhiteSpace(LinkTitle);
                    var noDescription = string.IsNullOrWhiteSpace(Description);
                    if (noTitle && noDescription)
                        Notice = meta.BlockedByVerification
                            ? Loc.K("editor.verificationRequired")
                            : Loc.K("editor.notFound.titleDescription");
                    else if (noTitle)
                        Notice = Loc.K("editor.notFound.title");
                    break;

                case FetchField.Title:
                    if (!string.IsNullOrWhiteSpace(meta.Title)) SetFetchedTitle(meta.Title.Trim());
                    else Notice = Loc.K("editor.notFound.title");
                    break;

                case FetchField.Description:
                    if (!string.IsNullOrWhiteSpace(meta.Description)) SetFetchedDescription(meta.Description.Trim());
                    else Notice = Loc.K("editor.notFound.description");
                    break;

                case FetchField.Icon:
                    if (!string.IsNullOrWhiteSpace(meta.FaviconUrl)) await ApplyFaviconAsync(meta.FaviconUrl);
                    else Notice = Loc.K("editor.notFound.icon");
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // 用户取消 / 关闭编辑器：这不是失败，不该留错误行（那个 VM 也已经不在界面上了）
            return;
        }
        catch (Exception ex)
        {
            // 界面文案承诺"详情见日志"，这里就必须真的把详情落下去：
            // 曾经是个光秃 catch（异常到手即弃），于是日志里空无一物、无从排查（曾有一次就是这么耗掉的）。
            LpLog.Error($"metadata auto-parse failed: {Url}", ex);
            Notice = Loc.K("editor.err.autoParseFailed");
        }
        finally
        {
            IsFetching = false;
            SetFetchingField(null);
        }
    }

    /// <summary>把解析出的图标地址设为待写入值、复位「清除」标志，并拉取到磁盘缓存在头部卡片实时预览
    /// （失败时按站点根 /favicon.ico 回落；不走第三方聚合源）。</summary>
    private async Task ApplyFaviconAsync(string faviconUrl)
    {
        var token = BeginFaviconPreview(faviconUrl);
        var preview = await LoadFaviconPreviewAsync(faviconUrl);
        if (token == _faviconPreviewToken) Favicon = preview;
    }

    /// <summary>一键解析用：图标地址立即记下（保存要用），预览在后台加载，不阻塞标题/描述落地。</summary>
    private void ApplyFaviconInBackground(string faviconUrl)
    {
        var token = BeginFaviconPreview(faviconUrl);
        _ = ApplyFaviconPreviewAsync(faviconUrl, token);
    }

    private int BeginFaviconPreview(string faviconUrl)
    {
        _pendingFaviconUrl = faviconUrl;
        _clearFavicon = false;
        return ++_faviconPreviewToken;
    }

    private async Task ApplyFaviconPreviewAsync(string faviconUrl, int token)
    {
        var preview = await LoadFaviconPreviewAsync(faviconUrl);
        if (token == _faviconPreviewToken) Favicon = preview;   // 晚到的旧图不得覆盖新状态
    }

    private static Task<System.Windows.Media.Imaging.BitmapImage?> LoadFaviconPreviewAsync(string faviconUrl)
        => Task.Run<System.Windows.Media.Imaging.BitmapImage?>(async () =>
        {
            try
            {
                if (!await LinkPocket.Contracts.FaviconCache.EnsureCachedAsync(faviconUrl))
                    LpLog.Error($"favicon download failed (including fallback): {faviconUrl}", null);
                return Services.FaviconService.LoadFromCache(faviconUrl);
            }
            catch { return Services.FaviconService.LoadFromCache(faviconUrl); }
        });

    /// <summary>清除图标（仅编辑模式）：保存时写入空 favicon 覆盖原图标，头部立即回落默认图标。</summary>
    private void ClearFavicon()
    {
        _clearFavicon = true;
        _pendingFaviconUrl = null;
        _faviconPreviewToken++;   // 作废还在后台加载的预览，别让它把"已清除"又画回来
        Favicon = null;
    }

    /// <summary>编辑模式预填。加载期间置 IsLoading（禁用保存/解析）；预填只填空字段——
    /// 慢加载完成不得覆盖用户已输入的内容（消除 fire-and-forget 与用户输入的竞态）。
    /// 取数走 LinkGetAsync 单点查询，不再全量拉取后 FirstOrDefault。</summary>
    private async Task LoadForEditAsync()
    {
        IsLoading = true;
        try
        {
            var link = await _client.LinkGetAsync(_editLinkId!);
            if (link == null) { _host.CloseEditorPage(); return; }
            if (!_host.IsEditorPageOpen) return;   // 加载期间用户已取消：丢弃结果，不再写已废弃的 VM
            // 仅当字段仍为空才填充：用户此刻的输入优先，预填只补缺
            if (string.IsNullOrEmpty(Url)) Url = link.Url;
            // 用户若在加载期间已把地址改到别的目标，旧链接的标题/描述不该再预填（那是另一个站点的值）
            var sameTarget = string.Equals(Url.Trim(), link.Url.Trim(), StringComparison.Ordinal);
            var prefilledTitle = false;
            var prefilledDescription = false;
            if (sameTarget)
            {
                if (string.IsNullOrWhiteSpace(LinkTitle)) { LinkTitle = link.Title; prefilledTitle = true; }
                if (string.IsNullOrEmpty(Description)) { Description = link.Description ?? ""; prefilledDescription = true; }
            }
            // 记下“这两格来自旧链接”：用户改地址 = 换了目标，没动过的预填值随旧目标一起作废
            if (prefilledTitle) _loadedTitle = LinkTitle;
            if (prefilledDescription) _loadedDescription = Description;
            // 已有 favicon 时头部直接展示真实图标（与详情页一致；与解析共用同一条带代际的预览链路）
            if (!string.IsNullOrEmpty(link.FaviconUrl))
                await ApplyFaviconAsync(link.FaviconUrl);
        }
        catch (Exception)
        {
            Error = Loc.K("editor.err.loadFailed");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task SaveAsync()
    {
        Error = null;
        if (string.IsNullOrWhiteSpace(Url)) { Error = Loc.K("editor.urlRequired"); return; }
        if (!Uri.TryCreate(Url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        { Error = Loc.K("editor.urlInvalid"); return; }
        if (string.IsNullOrWhiteSpace(LinkTitle)) { Error = Loc.K("editor.titleRequired"); return; }

        try
        {
            IsLoading = true;
            if (IsEditMode)
            {
                // 不传 listId → 保持原所属目录不变；faviconUrl：清除标志写空串，有解析结果写新值，否则不动
                var favicon = _clearFavicon ? "" : _pendingFaviconUrl;
                await _client.LinkUpdateAsync(_editLinkId!, url: Url.Trim(), title: LinkTitle.Trim(),
                    description: Description.Trim(), faviconUrl: favicon);
            }
            else
            {
                // 原文保存（与编辑分支一致）：绝不二次解码——%23/%2F/%3F 等合法编码在
                // 校验时已验证为合法 http(s) URL，UnescapeDataString 会破坏其语义
                await _client.LinkCreateAsync(
                    url: Url.Trim(),
                    title: LinkTitle.Trim(),
                    description: string.IsNullOrWhiteSpace(Description) ? null : Description.Trim(),
                    listId: _createListId,
                    isImportant: false,
                    autoFetchMetadata: false,
                    faviconUrl: _pendingFaviconUrl);
            }

            IsLoading = false;   // 保存完成即收加载态（页面随后关闭，属性通知变窄窗口）
            _host.CloseEditorPage();
            // 立即真刷新（不等 300ms 事件防抖）：新建/编辑后的行随查询结果落地。
            // 不靠事件链"稍后对齐"——用户点保存之后应当立刻在列表里看到结果。
            await _host.RefreshPreservingSelectionAsync();
            await _host.DetailPage.ReloadIfOpenAsync(); // 详情页若在编辑器下层，同步刷新
        }
        catch (Exception)
        {
            Error = Loc.K("editor.err.saveFailed");
        }
        finally
        {
            IsLoading = false;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
