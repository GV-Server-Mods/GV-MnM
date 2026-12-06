using ProtoBuf;
using Sandbox.Game;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VRage.ModAPI;

namespace AutoRepair
{
    public enum RepairErrors
    {
        None,
        Missing_Components,
        Completed,
        Not_Static,
        Speed_Must_Be_Under_2_m_s,
        Not_Enough_Completed_Blocks,
        Ready_To_Activate,
        Projector_Needs_Owner,
        Not_Majority_Owner_Of_Grid,
        Building_Needs_MGP,
        No_Containers
    }

    public enum Mode
    {
        Repair,
        Build,
        Grind
    }

    // The server owns these. The field numbers are what saved blocks hold, so they never change: running jobs and boost time
    // survive an update. A terminal field set on the server goes to every player; set on a client, it is a request the server
    // checks (Logic.ApplyClientChange). The two timers stay on the server and are saved with the world.
    [ProtoContract]
    public class Settings
    {
        [ProtoMember(1)] public bool? _enabled = null;
        [ProtoMember(2)] public long? _blockId = null;
        [ProtoMember(3)] public int? _buildTimer = null;
        [ProtoMember(4)] public int? _tokenTimer = null;
        [ProtoMember(5)] public bool? _activated = null;
        [ProtoMember(6)] public int? _tokensToAdd = null;
        [ProtoMember(7)] public bool? _allowRepairs = null;
        [ProtoMember(8)] public bool? _allowBuild = null;
        [ProtoMember(9)] public bool? _boostEnabled = null;
        //[ProtoMember(10)] public Mode? _currentMode = null;
        [ProtoMember(11)] public long? _selectedAssembler = null;

        public Settings()
        {
        }

        public Settings(long id)
        {
            _blockId = id;
        }

        public Settings(Settings rhs)
        {
            _enabled = rhs._enabled;
            _blockId = rhs._blockId;
            _buildTimer = rhs._buildTimer;
            _tokenTimer = rhs._tokenTimer;
            _activated = rhs._activated;
            _tokensToAdd = rhs._tokensToAdd;
            _allowRepairs = rhs._allowRepairs;
            _allowBuild = rhs._allowBuild;
            _boostEnabled = rhs._boostEnabled;
            _selectedAssembler = rhs._selectedAssembler;
        }

        private Settings Change()
        {
            return new Settings(_blockId ?? 0);
        }

        public long SelectedAssembler
        {
            get { return _selectedAssembler ?? 0; }
            set
            {
                if (_selectedAssembler == value)
                    return;
                _selectedAssembler = value;
                var change = Change();
                change._selectedAssembler = value;
                Comms.SyncSettings(change);
            }
        }

        public bool BoostEnabled
        {
            get { return _boostEnabled ?? false; }
            set
            {
                if (_boostEnabled == value)
                    return;
                _boostEnabled = value;
                var change = Change();
                change._boostEnabled = value;
                Comms.SyncSettings(change);
            }
        }

        public bool AllowRepairs
        {
            get { return _allowRepairs ?? false; }
            set
            {
                if (_allowRepairs == value)
                    return;
                _allowRepairs = value;
                var change = Change();
                change._allowRepairs = value;
                Comms.SyncSettings(change);
            }
        }

        public bool AllowBuild
        {
            get { return _allowBuild ?? false; }
            set
            {
                if (_allowBuild == value)
                    return;
                _allowBuild = value;
                var change = Change();
                change._allowBuild = value;
                Comms.SyncSettings(change);
            }
        }

        // A client never sets this itself: Activate asks the server, which checks the grid first.
        public bool Activated
        {
            get { return _activated ?? false; }
            set
            {
                if (_activated == value)
                    return;
                _activated = value;
                var change = Change();
                change._activated = value;
                Comms.SyncSettings(change);
            }
        }

        public bool Enabled
        {
            get { return _enabled ?? false; }
            set
            {
                if (_enabled == value)
                    return;
                _enabled = value;
                var change = Change();
                change._enabled = value;
                Comms.SyncSettings(change);
            }
        }

        public int TokensToAdd
        {
            get { return _tokensToAdd ?? 0; }
            set
            {
                if (_tokensToAdd == value)
                    return;
                _tokensToAdd = value;
                var change = Change();
                change._tokensToAdd = value;
                Comms.SyncSettings(change);
            }
        }

        // Server only, never sent: boost seconds left, and whole seconds left on the current block (for the panel and the save).
        public int TokenTimer
        {
            get { return _tokenTimer ?? 0; }
            set { _tokenTimer = value; }
        }

        public int BuildTimer
        {
            get { return _buildTimer ?? 0; }
            set { _buildTimer = value; }
        }

        // On a client: applies a change the server sent. Terminal fields only.
        public void ApplyFromServer(Settings change)
        {
            if (change._enabled.HasValue)
                _enabled = change._enabled;
            if (change._activated.HasValue)
                _activated = change._activated;
            if (change._tokensToAdd.HasValue)
                _tokensToAdd = change._tokensToAdd;
            if (change._allowRepairs.HasValue)
                _allowRepairs = change._allowRepairs;
            if (change._allowBuild.HasValue)
                _allowBuild = change._allowBuild;
            if (change._boostEnabled.HasValue)
                _boostEnabled = change._boostEnabled;
            if (change._selectedAssembler.HasValue)
                _selectedAssembler = change._selectedAssembler;
        }
    }
}
