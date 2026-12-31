using Android.App;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using Google.Android.Material.AppBar;
using Google.Android.Material.Button;
using Google.Android.Material.Card;
using Google.Android.Material.Dialog;
using iGallery.Android.Services;
using iGallery.Core.Models;
using iGallery.Core.Services;

namespace iGallery.Android.Activities;

[Activity(Label = "Video-Wiedergabelisten", Theme = "@style/Theme.iGallery")]
public sealed class VideoPlaylistActivity : AppCompatActivity
{
    public const string ExtraPlaylistId = "playlist_id";

    private GalleryAppState _state = null!;
    private MaterialToolbar _toolbar = null!;
    private MaterialButton _btnTopAction = null!;
    private LinearLayout _actionRow = null!;
    private LinearLayout _container = null!;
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
        _container = FindViewById<LinearLayout>(Resource.Id.listContainer)!;
        _txtEmpty = FindViewById<TextView>(Resource.Id.txtEmpty)!;

        _toolbar.NavigationClick += (_, _) => HandleBack();
        _btnTopAction.Click += (_, _) =>
        {
            if (_selectedPlaylist is null)
                ShowCreatePlaylistDialog();
            else
                ShowAddVideosDialog(_selectedPlaylist);
        };

        FindViewById<MaterialButton>(Resource.Id.btnPlayPlaylist)!.Click += (_, _) =>
        {
            if (_selectedPlaylist is not null)
                StartPlayer(_selectedPlaylist, 0);
        };

        FindViewById<MaterialButton>(Resource.Id.btnRenamePlaylist)!.Click += (_, _) =>
        {
            if (_selectedPlaylist is not null)
                ShowRenamePlaylistDialog(_selectedPlaylist);
        };

        FindViewById<MaterialButton>(Resource.Id.btnDeletePlaylist)!.Click += (_, _) =>
        {
            if (_selectedPlaylist is not null)
                ConfirmDeletePlaylist(_selectedPlaylist);
        };

        var startId = Intent?.GetStringExtra(ExtraPlaylistId);
        if (!string.IsNullOrWhiteSpace(startId))
            _selectedPlaylist = _state.Settings.VideoPlaylists.FirstOrDefault(p => p.Id == startId);

        Render();
    }

    public override void OnBackPressed()
    {
        if (!HandleBack())
            base.OnBackPressed();
    }

    private bool HandleBack()
    {
        if (_selectedPlaylist is not null && string.IsNullOrWhiteSpace(Intent?.GetStringExtra(ExtraPlaylistId)))
        {
            _selectedPlaylist = null;
            Render();
            return true;
        }
        Finish();
        return true;
    }

    private void Render()
    {
        _container.RemoveAllViews();

        if (_selectedPlaylist is null)
        {
            _toolbar.Title = "Video-Wiedergabelisten";
            _toolbar.Subtitle = $"{_state.Settings.VideoPlaylists.Count} Listen";
            _btnTopAction.Text = "Neu";
            _actionRow.Visibility = ViewStates.Gone;

            var playlists = _state.Settings.VideoPlaylists;
            if (playlists.Count == 0)
            {
                _txtEmpty.Visibility = ViewStates.Visible;
                _txtEmpty.Text = "Noch keine Wiedergabelisten.\nTippe oben auf „Neu“, um eine zu erstellen.";
                return;
            }

            _txtEmpty.Visibility = ViewStates.Gone;
            foreach (var pl in playlists)
            {
                var card = BuildCard();
                var row = new LinearLayout(this)
                {
                    Orientation = Orientation.Horizontal
                };
                row.SetGravity(GravityFlags.CenterVertical);
                var pad = UiHelpers.Dp(this, 14);
                row.SetPadding(pad, pad, pad, pad);

                var info = new LinearLayout(this) { Orientation = Orientation.Vertical };
                var title = new TextView(this)
                {
                    Text = pl.Name,
                    TextSize = 15f
                };
                title.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
                title.SetTextColor(Color.ParseColor("#F1F5F9"));

                var sub = new TextView(this)
                {
                    Text = $"{pl.Items.Count} Video(s)",
                    TextSize = 12f
                };
                sub.SetTextColor(Color.ParseColor("#94A3B8"));
                info.AddView(title);
                info.AddView(sub);

                var btnPlay = new ImageButton(this);
                btnPlay.SetImageResource(Resource.Drawable.ic_play);
                btnPlay.SetBackgroundColor(Color.Transparent);
                btnPlay.Click += (_, _) => StartPlayer(pl, 0);

                row.AddView(info, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                row.AddView(btnPlay, new LinearLayout.LayoutParams(UiHelpers.Dp(this, 42), UiHelpers.Dp(this, 42)));

                card.AddView(row);
                card.Click += (_, _) =>
                {
                    _selectedPlaylist = pl;
                    Render();
                };

                _container.AddView(card);
            }
        }
        else
        {
            _toolbar.Title = _selectedPlaylist.Name;
            _toolbar.Subtitle = $"{_selectedPlaylist.Items.Count} Video(s)";
            _btnTopAction.Text = "Videos";
            _actionRow.Visibility = ViewStates.Visible;

            if (_selectedPlaylist.Items.Count == 0)
            {
                _txtEmpty.Visibility = ViewStates.Visible;
                _txtEmpty.Text = "Diese Wiedergabeliste ist leer.\nTippe oben auf „+ Videos“, um Videos hinzuzufügen.";
                return;
            }

            _txtEmpty.Visibility = ViewStates.Gone;
            for (var i = 0; i < _selectedPlaylist.Items.Count; i++)
            {
                var idx = i;
                var entry = _selectedPlaylist.Items[i];
                var card = BuildCard();
                var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
                row.SetGravity(GravityFlags.CenterVertical);
                row.SetPadding(UiHelpers.Dp(this, 12), UiHelpers.Dp(this, 10), UiHelpers.Dp(this, 6), UiHelpers.Dp(this, 10));

                var info = new LinearLayout(this) { Orientation = Orientation.Vertical };
                var title = new TextView(this)
                {
                    Text = $"{i + 1}. {entry.FileName}",
                    TextSize = 14f
                };
                title.SetTextColor(Color.ParseColor("#F1F5F9"));
                title.SetMaxLines(1);

                var dur = entry.DurationMs > 0 ? $" · {MediaFileHelper.FormatDuration(entry.DurationMs)}" : string.Empty;
                var sub = new TextView(this)
                {
                    Text = $"{entry.DirectoryName}{dur}",
                    TextSize = 11f
                };
                sub.SetTextColor(Color.ParseColor("#94A3B8"));
                info.AddView(title);
                info.AddView(sub);
                info.Click += (_, _) => StartPlayer(_selectedPlaylist, idx);

                var btnUp = BuildIconBtn(Resource.Drawable.ic_arrow_up, idx > 0);
                btnUp.Click += (_, _) => MoveEntry(_selectedPlaylist, idx, idx - 1);

                var btnDown = BuildIconBtn(Resource.Drawable.ic_arrow_down, idx < _selectedPlaylist.Items.Count - 1);
                btnDown.Click += (_, _) => MoveEntry(_selectedPlaylist, idx, idx + 1);

                var btnDel = BuildIconBtn(Resource.Drawable.ic_delete, true);
                btnDel.SetColorFilter(Color.ParseColor("#F87171"));
                btnDel.Click += (_, _) =>
                {
                    _selectedPlaylist.Items.RemoveAt(idx);
                    _state.SaveSettings();
                    Render();
                };

                row.AddView(info, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
                row.AddView(btnUp, new LinearLayout.LayoutParams(UiHelpers.Dp(this, 36), UiHelpers.Dp(this, 36)));
                row.AddView(btnDown, new LinearLayout.LayoutParams(UiHelpers.Dp(this, 36), UiHelpers.Dp(this, 36)));
                row.AddView(btnDel, new LinearLayout.LayoutParams(UiHelpers.Dp(this, 36), UiHelpers.Dp(this, 36)));

                card.AddView(row);
                _container.AddView(card);
            }
        }
    }

    private MaterialCardView BuildCard()
    {
        var card = new MaterialCardView(this)
        {
            Radius = UiHelpers.Dp(this, 14),
            StrokeWidth = UiHelpers.Dp(this, 1)
        };
        card.SetCardBackgroundColor(Color.ParseColor("#161B22"));
        card.StrokeColor = Color.ParseColor("#2E3746");
        var lp = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            BottomMargin = UiHelpers.Dp(this, 8)
        };
        card.LayoutParameters = lp;
        return card;
    }

    private ImageButton BuildIconBtn(int iconRes, bool enabled)
    {
        var btn = new ImageButton(this)
        {
            Enabled = enabled,
            Alpha = enabled ? 1f : 0.3f
        };
        btn.SetImageResource(iconRes);
        btn.SetBackgroundColor(Color.Transparent);
        btn.SetPadding(UiHelpers.Dp(this, 6), UiHelpers.Dp(this, 6), UiHelpers.Dp(this, 6), UiHelpers.Dp(this, 6));
        return btn;
    }

    private void MoveEntry(VideoPlaylist playlist, int fromIndex, int toIndex)
    {
        if (toIndex < 0 || toIndex >= playlist.Items.Count) return;
        var item = playlist.Items[fromIndex];
        playlist.Items.RemoveAt(fromIndex);
        playlist.Items.Insert(toIndex, item);
        _state.SaveSettings();
        Render();
    }

    private void ShowCreatePlaylistDialog()
    {
        var input = new EditText(this) { Hint = "Name (z. B. Urlaubsvideos)" };
        input.SetTextColor(Color.ParseColor("#F1F5F9"));
        input.SetHintTextColor(Color.ParseColor("#94A3B8"));
        var wrap = new FrameLayout(this);
        wrap.SetPadding(UiHelpers.Dp(this, 20), UiHelpers.Dp(this, 8), UiHelpers.Dp(this, 20), 0);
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
        input.SetTextColor(Color.ParseColor("#F1F5F9"));
        var wrap = new FrameLayout(this);
        wrap.SetPadding(UiHelpers.Dp(this, 20), UiHelpers.Dp(this, 8), UiHelpers.Dp(this, 20), 0);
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
            .SetTitle("Wiedergabeliste löschen?")
            .SetMessage($"'{playlist.Name}' wird entfernt. Die eigentlichen Videos bleiben erhalten.")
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

    private void ShowAddVideosDialog(VideoPlaylist playlist)
    {
        var allVideos = _state.GetAllVideoItems();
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
            .SetTitle("Videos hinzufügen")
            .SetMultiChoiceItems(labels, checkedFlags, (_, e) => checkedFlags[e.Which] = e.IsChecked)
            .SetPositiveButton("Übernehmen", (_, _) =>
            {
                var selected = new List<MediaItem>();
                for (var i = 0; i < allVideos.Count; i++)
                {
                    if (checkedFlags[i])
                        selected.Add(allVideos[i]);
                }
                _state.AddVideosToPlaylist(playlist, selected);
                Render();
            })
            .SetNegativeButton("Abbrechen", (_, _) => { })
            .Show();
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
}
