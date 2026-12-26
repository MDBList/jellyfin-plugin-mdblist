The watched and ratings sync, apart from any media server.

It has three simple jobs:

1. **The user changes something.** It goes in a small saved queue
   (`QueuedChange`) with the time it was made, and stays there until MDBList has
   it.
2. **MDBList changes something.** Its journal says what, removals too, and the
   library gets that.
3. **A title is added to the library.** MDBList is asked about it, once, as the
   journal since the last sync says nothing about older watches and ratings.
   So is one whose other copy got a change that replaced one MDBList never had:
   nothing may have changed there, so its journal doesn't say.

When a title changed on both sides, the later watch wins, and otherwise the
later change.

For each library item it remembers what it last had (`SeenCopy`). That tells an
added item from one seen before, and a watch or rating given while the plugin
wasn't running from one already sent.

**An item that lost its watch or rating, or is gone, is never taken for the user
clearing it.** Only the server saying so is, at the moment it happens. A clear
made while the plugin isn't running is therefore not sent: it's easy to do
again, while a lost history isn't.
