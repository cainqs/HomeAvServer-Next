#!/usr/bin/env python3
"""
Fill missing director and actors data from JSON file to PostgreSQL
Usage: python3 fill_missing_data.py [json_file_path] [batch_size]
"""

import json
import psycopg2
import sys
import os
from datetime import datetime

def main():
    json_file_path = sys.argv[1] if len(sys.argv) > 1 else os.environ.get("EXPORT_JSON", "")
    batch_size = int(sys.argv[2]) if len(sys.argv) > 2 else 1000

    if not json_file_path:
        print("用法: python3 fill_missing_data.py <json_file> [batch_size]  或设置 EXPORT_JSON 环境变量")
        sys.exit(1)

    print(f"[{datetime.now()}] Starting data fill process")
    print(f"JSON file: {json_file_path}")
    print(f"Batch size: {batch_size}")

    # Connect to PostgreSQL
    print(f"\n[{datetime.now()}] Connecting to PostgreSQL...")
    db_host = os.environ.get("PGHOST", "")
    db_port = int(os.environ.get("PGPORT", "9097"))
    db_user = os.environ.get("PGUSER", "")
    db_password = os.environ.get("PGPASSWORD", "")
    db_name = os.environ.get("PGDATABASE", "javlibrary")

    if not db_host or not db_user or not db_password:
        print("请设置环境变量：PGHOST、PGUSER、PGPASSWORD（可选 PGPORT/PGDATABASE）")
        sys.exit(1)

    conn = psycopg2.connect(
        host=db_host,
        port=db_port,
        user=db_user,
        password=db_password,
        dbname=db_name
    )
    conn.autocommit = False
    cur = conn.cursor()
    print(f"[{datetime.now()}] Connected successfully")

    # Load JSON file
    print(f"\n[{datetime.now()}] Loading JSON file...")
    with open(json_file_path, 'r', encoding='utf-8') as f:
        json_data = json.load(f)
    print(f"[{datetime.now()}] Loaded {len(json_data)} records from JSON")

    # Build JSON lookup by code (case-insensitive)
    print(f"\n[{datetime.now()}] Building JSON lookup...")
    json_by_code = {}
    for item in json_data:
        code = item.get('av_id', '')
        if not code:
            continue
        code = code.upper()

        # Parse infos to extract actors and makers
        actors = []
        makers = []
        first_maker = None
        try:
            infos = item.get('infos', '')
            if isinstance(infos, str):
                infos = json.loads(infos)
            for info in infos:
                t = info.get('Type')
                name = info.get('Name', '')
                if not name:
                    continue
                if t == 2:  # Actor
                    actors.append(name)
                elif t == 5:  # Maker
                    makers.append(name)
                    if first_maker is None:
                        first_maker = name
        except (json.JSONDecodeError, Exception):
            pass

        json_by_code[code] = {
            'title': item.get('name', ''),
            'actors': actors,
            'makers': makers,
            'first_maker': first_maker,
            'genres': [],
            'release_date': item.get('release_date', '')
        }

    print(f"[{datetime.now()}] Built lookup with {len(json_by_code)} unique codes")

    # Get all codes from PostgreSQL
    print(f"\n[{datetime.now()}] Fetching codes from PostgreSQL...")
    cur.execute("SELECT UPPER(code) FROM videos WHERE code IS NOT NULL AND code != ''")
    pg_codes = set(row[0] for row in cur.fetchall())
    print(f"[{datetime.now()}] Found {len(pg_codes)} codes in PostgreSQL")

    # Find matching codes
    matching_codes = [code for code in pg_codes if code in json_by_code]
    print(f"[{datetime.now()}] Found {len(matching_codes)} matching codes")

    # Process in batches - update director
    print(f"\n[{datetime.now()}] === PHASE 1: Updating Director ===")

    total_batches = (len(matching_codes) + batch_size - 1) // batch_size
    updated_director = 0
    updated_actors = 0

    for batch_num in range(total_batches):
        start_idx = batch_num * batch_size
        end_idx = min(start_idx + batch_size, len(matching_codes))
        batch_codes = matching_codes[start_idx:end_idx]

        for code in batch_codes:
            json_record = json_by_code[code]

            # Check if PG record needs director update
            cur.execute("""
                SELECT id, director, actors FROM videos
                WHERE UPPER(code) = %s
            """, (code,))

            row = cur.fetchone()
            if not row:
                continue

            video_id, current_director, current_actors = row
            updates = []

            # Check director - only update if PG is empty/null and JSON has maker
            needs_director_update = False
            if current_director is None or current_director == '' or current_director == 'null' or current_director == '[]':
                if json_record['first_maker']:
                    needs_director_update = True

            # Check actors - only update if PG is empty/null and JSON has actors
            needs_actors_update = False
            if current_actors is None or current_actors == '' or current_actors == 'null' or current_actors == '[]' or current_actors == '[""]':
                if json_record['actors']:
                    needs_actors_update = True

            if needs_director_update or needs_actors_update:
                if needs_director_update:
                    updates.append("director = %s")
                if needs_actors_update:
                    updates.append("actors = %s::jsonb")
                updates.append("updated_at = CURRENT_TIMESTAMP")

                params = []
                if needs_director_update:
                    params.append(json_record['first_maker'])
                if needs_actors_update:
                    params.append(json.dumps(json_record['actors'], ensure_ascii=False))
                params.append(video_id)

                sql = f"UPDATE videos SET {', '.join(updates)} WHERE id = %s"
                cur.execute(sql, params)

                if needs_director_update:
                    updated_director += 1
                if needs_actors_update:
                    updated_actors += 1

        conn.commit()

        if (batch_num + 1) % 10 == 0 or batch_num == total_batches - 1:
            elapsed = datetime.now().strftime("%H:%M:%S")
            progress = end_idx / len(matching_codes) * 100
            print(f"[{elapsed}] Batch {batch_num + 1}/{total_batches} ({progress:.1f}%) - "
                  f"Updated director: {updated_director}, Updated actors: {updated_actors}")

    # Final summary
    print(f"\n[{datetime.now()}] === COMPLETED ===")
    print(f"Total matching records: {len(matching_codes)}")
    print(f"Updated director (maker) field: {updated_director}")
    print(f"Updated actors field: {updated_actors}")
    print(f"Total updates: {updated_director + updated_actors}")

    # Verify
    print(f"\n[{datetime.now()}] Verifying updates...")
    cur.execute("SELECT COUNT(*) FROM videos WHERE director IS NOT NULL AND director != '' AND director != 'null'")
    pg_with_director = cur.fetchone()[0]
    print(f"Videos with director now: {pg_with_director}")

    cur.execute("SELECT COUNT(*) FROM videos WHERE actors IS NOT NULL AND actors != '[]' AND actors != 'null' AND actors != '[\"\"]'")
    pg_with_actors = cur.fetchone()[0]
    print(f"Videos with actors now: {pg_with_actors}")

    cur.close()
    conn.close()
    print(f"\n[{datetime.now()}] Done!")

if __name__ == "__main__":
    main()
