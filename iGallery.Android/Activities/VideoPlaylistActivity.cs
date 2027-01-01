using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.Activity;
using AndroidX.AppCompat.App;
using AndroidX.RecyclerView.Widget;
using Google.Android.Material.AppBar;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using Google.Android.Material.Dialog;
using Google.Android.Material.Snackbar;
using iGallery.Android.Adapters;
using iGallery.Android.Services;
using iGallery.Core.Models;
using iGallery.Core.Services;

namespace iGallery.Android.Activities;

[Activity(Label = "Video-Wiedergabelisten", Theme = "@style/Theme.iGallery")]
public sealed class VideoPlaylistActivity : AppCompatActivity
{
    public const string ExtraPlaylistId = "playlist_id";
    private const string StateSelectedPlaylistId = "selected_playlist_id";

    private GalleryAppState _state = null!;
    private MaterialToolbar _toolbar = null!;
    private MaterialButton _btnTopAction = null!;
    private LinearLayout _actionRow = null!;
    private RecyclerView _recycler = null!;
    private TextView _txtEmpty = null!;

    private VideoPlaylist? _selectedPlaylist;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        SetContentView(Resource.Layout.activity_video_playlists);
        UiHelpers.ApplyRootSystemBarInsets(this);

        _state = GalleryAppState.Get(this);
        _toolbar = FindViewById<MaterialToolbar>(Resource.Id.toolbar)!;
        _btnTopAction = FindViewById<MaterialButton>(Resource.Id.btnTopAction)!;
        _actionRow = FindViewById<LinearLayout>(Resource.Id.playlistActionRow)!;
        _recycler = FindViewById<RecyclerView>(Resource.Id.recyclerPlaylists)!;
        _txtEmpty = FindViewById<TextView>(Resource.Id.txtEmpty)!;

        _recycler.SetLayoutManager(new LinearLayoutManager(this));

        _toolbar.NavigationClick += (_, _) => HandleBack();
        OnBackPressedDispatcher.AddCallback(this, new BackCallback(() => HandleBack()));

        _btnTopAction.Click += (_, _) =>
        {
            if (_selectedPlaylist is null)
                ShowCreatePlaylistDialog();
            else
                _ = ShowAddVideosDialogAsync(_selectedPlaylist);
        };

        FindViewById<MaterialButton>(Resource.Id.btnPlayPlaylist)!.Click += (_, _) =>
        {
            if (_selectedPlaylist is not null)
                StartPlayer(_selectedPlaylist, 0);
        };

        FindViewById<View>(Resource.Id.btnRenamePlaylist)!.Click += (_, _) =>
        {
            if (_selectedPlaylist is not null)
                ShowRenamePlaylistDialog(_selectedPlaylist);
        };

        FindViewById<View>(Resource.Id.btnDeletePlaylist)!.Click += (_, _) =>
        {
            if (_selectedPlaylist is not null)
                ConfirmDeletePlaylist(_selectedPlaylist);
        };

        var startId = savedInstanceState?.GetString(StateSelectedPlaylistId)
                      ?? Intent?.GetStringExtra(ExtraPlaylistId);
        if (!string.IsNullOrWhiteSpace(startId))
            _selectedPlaylist = _state.Settings.VideoPlaylists.FirstOrDefault(p => p.Id == startId);

        Render();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        if (_selectedPlaylist is not null)
            outState.PutString(StateSelectedPlaylistId, _selectedPlaylist.Id);
    }

    private void HandleBack()
    {
        if (_selectedPlaylist is not null && string.IsNullOrWhiteSpace(Intent?.GetStringExtra(ExtraPlaylistId)))
        {
            _selectedPlaylist = null;
            Render();
            return;
        }
        Finish();
    }

    private void Render()
    {
        if (_selectedPlaylist is null)
        {
            _toolbar.Title = "Video-Wiedergabelisten";
            var playlists = _state.Settings.VideoPlaylists;
            _toolbar.Subtitle = $"{playlists.Count} Listen";
            _btnTopAction.Text = "Neu";
            _actionRow.Visibility = ViewStates.Gone;

            if (playlists.Count == 0)
            {
                _recycler.SetAdapter(null);
                _txtEmpty.Visibility = ViewStates.Visible;
                _txtEmpty.Text = "Noch keine Wiedergabelisten.\nTippe oben auf „Neu“, um eine zu erstellen.";
                return;
            }

            _txtEmpty.Visibility = ViewStates.Gone;
            _recycler.SetAdapter(new PlaylistOverviewAdapter(
                playlists,
                onOpen: pl => { _selectedPlaylist = pl; Render(); },
                onPlay: pl => StartPlayer(pl, 0)));
            return;
        }

        var active = _selectedPlaylist;
        _toolbar.Title = active.Name;
        var totalMs = active.Items.Sum(x => Math.Max(0, x.DurationMs));
        _toolbar.Subtitle = totalMs > 0
            ? $"{active.Items.Count} Videos · {MediaFileHelper.FormatDuration(totalMs)}"
            : $"{active.Items.Count} Videos";
        _btnTopAction.Text = "+ Videos";
        _actionRow.Visibility = ViewStates.Visible;

        if (active.Items.Count == 0)
        {
            _recycler.SetAdapter(null);
            _txtEmpty.Visibility = ViewStates.Visible;
            _txtEmpty.Text = "Diese Wiedergabeliste ist noch leer.\nTippe oben auf „+ Videos“, um Videos hinzuzufügen.";
            return;
        }

        _txtEmpty.Visibility = ViewStates.Gone;
        _recycler.SetAdapter(new PlaylistItemsAdapter(
            active.Items,
            onPlay: idx => StartPlayer(active, idx),
            onMove: (idx, delta) =>
            {
                var target = idx + delta;
                if (target < 0 || target >= active.Items.Count) return;
                (active.Items[idx], active.Items[target]) = (active.Items[target], active.Items[idx]);
                _state.SaveSettings();
                Render();
            },
            onDelete: idx =>
            {
                if (idx < 0 || idx >= active.Items.Count) return;
                var removed = active.Items[idx];
                active.Items.RemoveAt(idx);
                _state.SaveSettings();
                Render();

                Snackbar.Make(_recycler, $"„{removed.FileName}“ entfernt", Snackbar.LengthLong)!
                    .SetAction("Rückgängig", _ =>
                    {
                        var insertAt = Math.Clamp(idx, 0, active.Items.Count);
                        active.Items.Insert(insertAt, removed);
                        _state.SaveSettings();
                        Render();
                    })!
                    .Show();
            }));
    }

    private void ShowCreatePlaylistDialog()
    {
        var input = new EditText(this) { Hint = "Name der Wiedergabeliste" };
        var wrap = new FrameLayout(this);
        var pad = UiHelpers.Dp(this, 18);
        wrap.SetPadding(pad, UiHelpers.Dp(this, 8), pad, 0);
        wrap.AddView(input);

        new MaterialAlertDialogBuilder(this)
            .SetTitle("Neue Wiedergabeliste")
            .SetView(wrap)
            .SetPositiveButton("Erstellen", (_, _) =>
            {
                var name = input.Text?.Trim();
                if (string.IsNullOrWhiteSpace(name)) return;
                var pl = new VideoPlaylist { Name = name };
                _state.Settings.VideoPlaylists.Add(pl);
                _state.SaveSettings();
                _selectedPlaylist = pl;
                Render();
            })
            .SetNegativeButton("Abbrechen", (_, _) => { })
            .Show();
    }

    private void ShowRenamePlaylistDialog(VideoPlaylist playlist)
    {
        var input = new EditText(this) { Text = playlist.Name };
        var wrap = new FrameLayout(this);
        var pad = UiHelpers.Dp(this, 18);
        wrap.SetPadding(pad, UiHelpers.Dp(this, 8), pad, 0);
        wrap.AddView(input);

        new MaterialAlertDialogBuilder(this)
            .SetTitle("Wiedergabeliste umbenennen")
            .SetView(wrap)
            .SetPositiveButton("Speichern", (_, _) =>
            {
                var name = input.Text?.Trim();
                if (string.IsNullOrWhiteSpace(name)) return;
                playlist.Name = name;
                _state.SaveSettings();
                Render();
            })
            .SetNegativeButton("Abbrechen", (_, _) => { })
            .Show();
    }

    private void ConfirmDeletePlaylist(VideoPlaylist playlist)
    {
        new MaterialAlertDialogBuilder(this)
            .SetTitle("Wiedergabeliste löschen")
            .SetMessage($"Möchtest du „{playlist.Name}“ wirklich löschen?")
            .SetPositiveButton("Löschen", (_, _) =>
            {
                _state.Settings.VideoPlaylists.Remove(playlist);
                _state.SaveSettings();
                _selectedPlaylist = null;
                Render();
            })
            .SetNegativeButton("Abbrechen", (_, _) => { })
            .Show();
    }

    private async Task ShowAddVideosDialogAsync(VideoPlaylist playlist)
    {
        var allVideos = await Task.Run(() => _state.GetAllVideoItems()).ConfigureAwait(false);
        RunOnUiThread(() =>
        {
            if (IsFinishing || IsDestroyed) return;
            if (allVideos.Count == 0)
            {
                Toast.MakeText(this, "Keine Videos in der Galerie gefunden.", ToastLength.Short)?.Show();
                return;
            }

            var labels = allVideos
                .Select(v => $"{v.FileName} ({v.DirectoryName}{(v.DurationMs > 0 ? $" · {v.FormattedDuration}" : "")})")
                .ToArray();
            var checkedFlags = allVideos
                .Select(v => playlist.Items.Any(e => e.MediaKey.Equals(v.Key, StringComparison.OrdinalIgnoreCase)))
                .ToArray();

            new MaterialAlertDialogBuilder(this)
                .SetTitle("Videos auswählen")
                .SetMultiChoiceItems(labels, checkedFlags, (_, e) => checkedFlags[e.Which] = e.IsChecked)
                .SetPositiveButton("Übernehmen", (_, _) =>
                {
                    var selected = new List<MediaItem>();
                    for (var i = 0; i < allVideos.Count; i++)
                    {
                        if (checkedFlags[i])
                            selected.Add(allVideos[i]);
                    }
                    _state.SyncPlaylistVideos(playlist, selected);
                    Render();
                })
                .SetNegativeButton("Abbrechen", (_, _) => { })
                .Show();
        });
    }

    private void StartPlayer(VideoPlaylist playlist, int startIndex)
    {
        if (playlist.Items.Count == 0)
        {
            Toast.MakeText(this, "Wiedergabeliste ist leer.", ToastLength.Short)?.Show();
            return;
        }

        var intent = new Intent(this, typeof(VideoPlayerActivity));
        intent.PutExtra(VideoPlayerActivity.ExtraPlaylistId, playlist.Id);
        intent.PutExtra(VideoPlayerActivity.ExtraStartIndex, startIndex);
        StartActivity(intent);
    }

    private sealed class BackCallback(Action onBack) : OnBackPressedCallback(true)
    {
        public override void HandleOnBackPressed() => onBack();
    }

    private sealed class PlaylistOverviewAdapter(
        List<VideoPlaylist> playlists,
        Action<VideoPlaylist> onOpen,
        Action<VideoPlaylist> onPlay) : RecyclerView.Adapter
    {
        public override int ItemCount => playlists.Count;

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var ctx = parent.Context!;
            var card = new MaterialCardView(ctx)
            {
                Radius = UiHelpers.Dp(ctx, 14),
                CardElevation = 0f,
                StrokeWidth = UiHelpers.Dp(ctx, 1)
            };
            card.SetCardBackgroundColor(Color.ParseColor("#161C26"));
            card.StrokeColor = Color.ParseColor("#2C3647");
            var lp = new RecyclerView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            lp.BottomMargin = UiHelpers.Dp(ctx, 10);
            card.LayoutParameters = lp;

            var row = new LinearLayout(ctx) { Orientation = global::Android.Widget.Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            var pad = UiHelpers.Dp(ctx, 14);
            row.SetPadding(pad, pad, UiHelpers.Dp(ctx, 8), pad);

            var info = new LinearLayout(ctx) { Orientation = global::Android.Widget.Orientation.Vertical };
            var title = new TextView(ctx) { TextSize = 16f };
            title.SetTypeface(null, TypefaceStyle.Bold);
            title.SetTextColor(Color.ParseColor("#F1F5F9"));
            var sub = new TextView(ctx) { TextSize = 12f };
            sub.SetTextColor(Color.ParseColor("#94A3B8"));
            info.AddView(title);
            info.AddView(sub);
            row.AddView(info, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            var playBtn = new ImageButton(ctx);
            playBtn.SetImageResource(Resource.Drawable.ic_play);
            playBtn.SetBackgroundResource(Resource.Drawable.bg_badge_circle);
            playBtn.SetColorFilter(Color.White);
            var playSize = UiHelpers.Dp(ctx, 44);
            row.AddView(playBtn, new LinearLayout.LayoutParams(playSize, playSize));

            card.AddView(row);
            var vh = new Holder(card, title, sub, playBtn);

            card.Click += (_, _) =>
            {
                var pos = vh.BindingAdapterPosition;
                if (pos >= 0 && pos < playlists.Count) onOpen(playlists[pos]);
            };
            playBtn.Click += (_, _) =>
            {
                var pos = vh.BindingAdapterPosition;
                if (pos >= 0 && pos < playlists.Count) onPlay(playlists[pos]);
            };
            return vh;
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is not Holder vh || position < 0 || position >= playlists.Count) return;
            var pl = playlists[position];
            vh.Title.Text = pl.Name;
            var totalMs = pl.Items.Sum(i => Math.Max(0, i.DurationMs));
            vh.Sub.Text = totalMs > 0
                ? $"{pl.Items.Count} Videos · {MediaFileHelper.FormatDuration(totalMs)}"
                : $"{pl.Items.Count} Videos";
        }

        private sealed class Holder(View itemView, TextView title, TextView sub, ImageButton playBtn) : RecyclerView.ViewHolder(itemView)
        {
            public TextView Title { get; } = title;
            public TextView Sub { get; } = sub;
            public ImageButton PlayBtn { get; } = playBtn;
        }
    }

    private sealed class PlaylistItemsAdapter(
        List<VideoPlaylistEntry> items,
        Action<int> onPlay,
        Action<int, int> onMove,
        Action<int> onDelete) : RecyclerView.Adapter
    {
        public override int ItemCount => items.Count;

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            var ctx = parent.Context!;
            var card = new MaterialCardView(ctx)
            {
                Radius = UiHelpers.Dp(ctx, 12),
                CardElevation = 0f,
                StrokeWidth = UiHelpers.Dp(ctx, 1)
            };
            card.SetCardBackgroundColor(Color.ParseColor("#161C26"));
            card.StrokeColor = Color.ParseColor("#2C3647");
            var lp = new RecyclerView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent);
            lp.BottomMargin = UiHelpers.Dp(ctx, 8);
            card.LayoutParameters = lp;

            var row = new LinearLayout(ctx) { Orientation = global::Android.Widget.Orientation.Horizontal };
            row.SetGravity(GravityFlags.CenterVertical);
            var pad = UiHelpers.Dp(ctx, 10);
            row.SetPadding(pad, pad, UiHelpers.Dp(ctx, 6), pad);

            var num = new TextView(ctx) { TextSize = 13f };
            num.SetTypeface(null, TypefaceStyle.Bold);
            num.SetTextColor(Color.ParseColor("#7C9BFF"));
            num.SetPadding(0, 0, UiHelpers.Dp(ctx, 10), 0);
            row.AddView(num);

            var info = new LinearLayout(ctx) { Orientation = global::Android.Widget.Orientation.Vertical };
            var title = new TextView(ctx) { TextSize = 14f };
            title.SetMaxLines(1);
            title.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
            title.SetTextColor(Color.ParseColor("#F1F5F9"));
            var sub = new TextView(ctx) { TextSize = 11f };
            sub.SetTextColor(Color.ParseColor("#94A3B8"));
            info.AddView(title);
            info.AddView(sub);
            row.AddView(info, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

            var btnSize = UiHelpers.Dp(ctx, 40);
            var btnUp = MakeIconBtn(ctx, Resource.Drawable.ic_arrow_up, "#94A3B8");
            var btnDown = MakeIconBtn(ctx, Resource.Drawable.ic_arrow_down, "#94A3B8");
            var btnDel = MakeIconBtn(ctx, Resource.Drawable.ic_delete, "#F87171");
            row.AddView(btnUp, new LinearLayout.LayoutParams(btnSize, btnSize));
            row.AddView(btnDown, new LinearLayout.LayoutParams(btnSize, btnSize));
            row.AddView(btnDel, new LinearLayout.LayoutParams(btnSize, btnSize));

            card.AddView(row);
            var vh = new Holder(card, num, title, sub, btnUp, btnDown, btnDel);

            card.Click += (_, _) =>
            {
                var pos = vh.BindingAdapterPosition;
                if (pos >= 0 && pos < items.Count) onPlay(pos);
            };
            btnUp.Click += (_, _) =>
            {
                var pos = vh.BindingAdapterPosition;
                if (pos >= 0) onMove(pos, -1);
            };
            btnDown.Click += (_, _) =>
            {
                var pos = vh.BindingAdapterPosition;
                if (pos >= 0) onMove(pos, +1);
            };
            btnDel.Click += (_, _) =>
            {
                var pos = vh.BindingAdapterPosition;
                if (pos >= 0) onDelete(pos);
            };
            return vh;
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            if (holder is not Holder vh || position < 0 || position >= items.Count) return;
            var entry = items[position];
            vh.Num.Text = $"{position + 1}.";
            vh.Title.Text = entry.FileName;
            vh.Sub.Text = entry.DurationMs > 0
                ? $"{entry.DirectoryName} · {MediaFileHelper.FormatDuration(entry.DurationMs)}"
                : entry.DirectoryName;
            vh.BtnUp.Enabled = position > 0;
            vh.BtnUp.Alpha = position > 0 ? 1f : 0.3f;
            vh.BtnDown.Enabled = position < items.Count - 1;
            vh.BtnDown.Alpha = position < items.Count - 1 ? 1f : 0.3f;
        }

        private static ImageButton MakeIconBtn(Context ctx, int iconRes, string hexColor)
        {
            var btn = new ImageButton(ctx);
            btn.SetImageResource(iconRes);
            btn.SetColorFilter(Color.ParseColor(hexColor));
            btn.SetBackgroundColor(Color.Transparent);
            return btn;
        }

        private sealed class Holder(View itemView, TextView num, TextView title, TextView sub, ImageButton up, ImageButton down, ImageButton del)
            : RecyclerView.ViewHolder(itemView)
        {
            public TextView Num { get; } = num;
            public TextView Title { get; } = title;
            public TextView Sub { get; } = sub;
            public ImageButton BtnUp { get; } = up;
            public ImageButton BtnDown { get; } = down;
            public ImageButton BtnDel { get; } = del;
        }
    }
}
