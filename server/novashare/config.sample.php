<?php
// Copy this file to config.php and fill in the database details (create an empty MySQL database + user in cPanel first).
return [
    'db_host' => 'localhost',
    'db_name' => 'CHANGE_ME',
    'db_user' => 'CHANGE_ME',
    'db_pass' => 'CHANGE_ME',

    // limits (bytes) - your hosting has 20 GB of disk, keep some room for the website itself
    'max_file_bytes'    => 1024 * 1024 * 1024,        // largest single file: 1 GB
    'group_quota_bytes' => 6 * 1024 * 1024 * 1024,    // total waiting files for one NovaShare group: 6 GB
    'total_quota_bytes' => 12 * 1024 * 1024 * 1024,   // everything stored by this server: 12 GB

    // files that were never downloaded are deleted automatically after this many hours
    'ready_ttl_hours'     => 168,   // 7 days
    'uploading_ttl_hours' => 24,    // unfinished uploads

    // only needed if you create a Cron Job that calls api.php?action=cron&key=...
    'cron_key' => 'CHANGE_ME_TO_A_LONG_RANDOM_TEXT',
];
