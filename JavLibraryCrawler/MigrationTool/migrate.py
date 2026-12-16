#!/usr/bin/env python3
"""
AV Data Migration Tool - Read from SQL file
From: SQL file (homeserver_av_model.sql)
To: PostgreSQL (javlibrary.videos)
"""

import json
import os
import re
import sys
from datetime import datetime
from typing import Dict, List, Any

try:
    import psycopg2
except ImportError:
    print("Missing psycopg2-binary. Install with:")
    print("  pip install psycopg2-binary")
    sys.exit(1)

# Configuration（通过环境变量注入，避免把机密写进源码）
SQL_FILE = os.environ.get("SQL_FILE", "")
NEW_CONFIG = {
    'host': os.environ.get("PGHOST", ""),
    'port': int(os.environ.get("PGPORT", "9097")),
    'database': os.environ.get("PGDATABASE", "javlibrary"),
    'user': os.environ.get("PGUSER", ""),
    'password': os.environ.get("PGPASSWORD", "")
}

if not SQL_FILE or not NEW_CONFIG['host'] or not NEW_CONFIG['user']:
    print("请设置环境变量：SQL_FILE、PGHOST、PGUSER、PGPASSWORD（可选 PGPORT/PGDATABASE）")
    sys.exit(1)

BATCH_SIZE = 5000
CLEAR_NEW_DB = True


def parse_infos(infos_json: str) -> Dict[str, Any]:
    """Parse infos JSON and extract actors, director, publisher, studio, genres"""
    result = {
        'actors': [],
        'director': '',
        'publisher': '',
        'studio': '',
        'genres': []
    }

    if not infos_json:
        return result

    try:
        infos = json.loads(infos_json)
        if not isinstance(infos, list):
            return result

        for item in infos:
            if not isinstance(item, dict):
                continue

            item_type = item.get('Type') or item.get('type') or 0
            name = item.get('Name') or item.get('name') or ''

            if not name:
                continue

            if item_type == 2:  # Actress
                result['actors'].append(name)
            elif item_type == 3:  # Director
                if not result['director']:
                    result['director'] = name
            elif item_type == 4:  # Studio
                if not result['studio']:
                    result['studio'] = name
            elif item_type == 5:  # Publisher
                if not result['publisher']:
                    result['publisher'] = name
            elif item_type in (1, 6, 7):  # Genre/Category/Tag
                result['genres'].append(name)

    except (json.JSONDecodeError, TypeError):
        pass

    return result


def connect_new_db():
    """Connect to PostgreSQL"""
    print("Connecting to new PostgreSQL database...")
    conn = psycopg2.connect(**NEW_CONFIG)
    conn.autocommit = False
    print("✓ Connected to new PostgreSQL database")
    return conn


def clear_new_database(conn):
    """Clear new database"""
    print("Clearing new database...")
    cursor = conn.cursor()
    cursor.execute("DELETE FROM videos")
    conn.commit()
    cursor.close()
    print("✓ Old data cleared")


def parse_sql_values(line: str) -> List[Dict[str, Any]]:
    """Parse a line from the SQL file and extract values"""
    results = []

    # Match INSERT INTO statement
    if not line.startswith('INSERT INTO'):
        return results

    # Find the VALUES section
    match = re.search(r'VALUES\s*(.+)', line, re.DOTALL)
    if not match:
        return results

    values_str = match.group(1)

    # Split by ),(
    # Be careful with nested structures
    # Format: (id,'av_id','name','url','pic_url','infos','file_name',length,site,'date','create','update','uuid')

    # Simple parser: find each row
    # Use a state machine to handle quoted strings

    rows = []
    current = ""
    in_quotes = False
    quote_char = None
    paren_depth = 0

    for char in values_str:
        if char in ("'", '"') and not in_quotes:
            in_quotes = True
            quote_char = char
            current += char
        elif char == quote_char and in_quotes:
            # Check for escaped quote
            current += char
            in_quotes = False
            quote_char = None
        elif char == '(' and not in_quotes:
            paren_depth += 1
            current += char
        elif char == ')' and not in_quotes:
            paren_depth -= 1
            current += char
            if paren_depth == 0 and current.strip():
                rows.append(current)
                current = ""
        else:
            current += char

    # Parse each row
    for row_str in rows:
        row_str = row_str.strip().strip(',')
        if not row_str.startswith('(') or not row_str.endswith(')'):
            continue

        row_str = row_str[1:-1]  # Remove outer parentheses

        # Split by comma, but not inside quotes
        fields = []
        field = ""
        in_quotes = False
        quote_char = None

        for char in row_str:
            if char in ("'", '"') and not in_quotes:
                in_quotes = True
                quote_char = char
                field += char
            elif char == quote_char and in_quotes:
                field += char
                in_quotes = False
                quote_char = None
            elif char == ',' and not in_quotes:
                fields.append(field.strip("'\""))
                field = ""
            else:
                field += char

        if field:
            fields.append(field.strip("'\""))

        # Should have 13 fields
        if len(fields) < 13:
            continue

        try:
            # Fields: id, av_id, name, url, pic_url, infos, file_name, length, site, release_date, create_time, update_time, uuid
            row_data = {
                'id': fields[0],
                'av_id': fields[1],
                'name': fields[2],
                'url': fields[3],
                'pic_url': fields[4],
                'infos': fields[5],
                'release_date': fields[9] if len(fields) > 9 else None,
                'create_time': fields[10] if len(fields) > 10 else None,
                'update_time': fields[11] if len(fields) > 11 else None,
            }
            results.append(row_data)
        except Exception as e:
            pass

    return results


def migrate_from_sql(sql_file: str, conn):
    """Migrate data from SQL file"""
    new_cursor = conn.cursor()

    print(f"Reading from: {sql_file}")
    print("This may take a while for large files...")

    processed = 0
    inserted = 0
    errors = 0
    batch = []

    with open(sql_file, 'r', encoding='utf-8', errors='ignore') as f:
        buffer = ""

        for line in f:
            buffer += line

            # Process when we have complete INSERT statements
            if 'INSERT INTO' in buffer and ');' in buffer:
                # Find complete INSERT statements
                while 'INSERT INTO' in buffer:
                    start = buffer.find('INSERT INTO')
                    end = buffer.find(');', start)

                    if end == -1:
                        # Not complete yet
                        buffer = buffer[start:]
                        break

                    stmt = buffer[start:end+2]
                    buffer = buffer[end+2:]

                    # Parse values from this statement
                    rows = parse_sql_values(stmt)

                    for row in rows:
                        try:
                            # Parse infos
                            parsed = parse_infos(row['infos'] or '[]')

                            # Prepare values
                            url = row['url'] or ''
                            code = row['av_id'] or ''
                            title = row['name'] or ''
                            actors_json = json.dumps(parsed['actors'], ensure_ascii=False)
                            director = parsed['director'] or None
                            publisher = parsed['publisher'] or None
                            studio = parsed['studio'] or None
                            genres_json = json.dumps(parsed['genres'], ensure_ascii=False)
                            cover_image = row['pic_url'] or ''

                            # Parse dates
                            release_date = None
                            if row['release_date']:
                                try:
                                    release_date = datetime.strptime(row['release_date'], '%Y-%m-%d').date()
                                except:
                                    pass

                            created_at = datetime.now()
                            if row['create_time']:
                                try:
                                    created_at = datetime.strptime(row['create_time'], '%Y-%m-%d %H:%M:%S')
                                except:
                                    pass

                            updated_at = datetime.now()
                            if row['update_time']:
                                try:
                                    updated_at = datetime.strptime(row['update_time'], '%Y-%m-%d %H:%M:%S')
                                except:
                                    pass

                            batch.append((url, code, title, actors_json, director, publisher, studio,
                                        genres_json, cover_image, release_date, created_at, updated_at))

                            processed += 1

                        except Exception as e:
                            errors += 1

                    # Batch insert
                    if len(batch) >= BATCH_SIZE:
                        for row_data in batch:
                            try:
                                new_cursor.execute("""
                                    INSERT INTO videos (url, code, title, actors, director, publisher, studio, genres, cover_image, release_date, created_at, updated_at)
                                    VALUES (%s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s)
                                    ON CONFLICT (url) DO NOTHING
                                """, row_data)
                                if new_cursor.rowcount > 0:
                                    inserted += 1
                            except Exception as e:
                                errors += 1

                        conn.commit()
                        batch = []

                        # Progress
                        print(f"\rProcessed: {processed:,} - Inserted: {inserted:,} - Errors: {errors:,}", end='', flush=True)

    # Insert remaining batch
    if batch:
        for row_data in batch:
            try:
                new_cursor.execute("""
                    INSERT INTO videos (url, code, title, actors, director, publisher, studio, genres, cover_image, release_date, created_at, updated_at)
                    VALUES (%s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s, %s)
                    ON CONFLICT (url) DO NOTHING
                """, row_data)
                if new_cursor.rowcount > 0:
                    inserted += 1
            except Exception as e:
                errors += 1

        conn.commit()

    new_cursor.close()

    print("\n")
    print("=== Migration Complete ===")
    print(f"Processed: {processed:,}")
    print(f"Inserted:  {inserted:,}")
    print(f"Errors:    {errors:,}")

    # Verify
    verify_cursor = conn.cursor()
    verify_cursor.execute("SELECT COUNT(*) FROM videos")
    new_count = verify_cursor.fetchone()[0]
    print(f"New database count: {new_count:,}")
    verify_cursor.close()


def main():
    print("=== AV Data Migration Tool ===")
    print("From: SQL file (homeserver_av_model.sql)")
    print("To: PostgreSQL (javlibrary.videos)")
    print()

    new_conn = connect_new_db()

    try:
        if CLEAR_NEW_DB:
            clear_new_database(new_conn)

        migrate_from_sql(SQL_FILE, new_conn)

    finally:
        new_conn.close()
        print("\nConnection closed.")


if __name__ == "__main__":
    main()