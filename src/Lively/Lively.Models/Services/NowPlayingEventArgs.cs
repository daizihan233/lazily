using System;
using System.Collections.Generic;

namespace Lively.Models.Services
{
    public class NowPlayingEventArgs : EventArgs
    {
        public string AlbumArtist { get; set; }
        public string AlbumTitle { get; set; }
        public int AlbumTrackCount { get; set; }
        public string Artist { get; set; }
        public List<string> Genres { get; set; }
        public string PlaybackType { get; set; }
        /// <summary>
        /// 0 stopped, 1 playing, 2 paused - the numbering Wallpaper Engine scenes expect from
        /// mediaPlaybackChanged.
        /// </summary>
        public int PlaybackState { get; set; }
        public string Subtitle { get; set; }
        public string Thumbnail { get; set; }
        public string Title { get; set; }
        public int TrackNumber { get; set; }
        //public ColorProperties Colors { get; set; }
    }
}
